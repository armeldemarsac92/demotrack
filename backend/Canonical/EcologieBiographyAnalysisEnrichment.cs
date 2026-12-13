using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class EcologieBiographyAnalysisEnrichment(EcologieBiographyConnector connector, IConfiguration configuration,
    MobilityResponsesClient responses, DocumentResponsesRun reading, SnapshotStore snapshots,
    NpgsqlDataSource dataSource, TimeProvider clock) : IEnrichmentProvider
{
    internal const string Source = EcologieBiographyConnector.Source;
    internal const string CollectionKey = Source + ":collection";
    internal const string CollectionVersion = "ecologie-biography-collection-v2";
    private const string CollectionInputVersion = "analysis-input:" + CollectionVersion;
    private const string Contract = EcologieBiographyReading.Contract;
    private const string InputVersion = "analysis-input:" + Contract;
    private const string Approvals = "Canonical:EcologieReading:Authorizations";

    public string Kind => Source;

    public async Task<SnapshotResult> QueueAsync(CollectionLease? lease, CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var (notices, received, indexSha256, gone) = await connector.CaptureAsync(token);
        if (notices.Count == 0)
        {
            var withdrawal = CollectionDocument(collectedAt, Convert.ToHexStringLower(Hash(new { indexSha256, gone }))) with
            {
                Version = "ecologie-biography-withdrawal-v1"
            };
            return await snapshots.AcceptEcologieWithdrawalAsync(withdrawal, received, gone, lease, token);
        }

        var selected = new List<AuthorizedNotice>(notices.Count);
        foreach (var notice in notices)
        {
            if (FindApproval(notice) is not { } approval)
                break;
            var allowed = approval.Items.ToHashSet();
            // The archive used to check a response contains only the approved passages. Keep the original numbering.
            var items = notice.CareerItems.Select((text, index) => allowed.Contains(index + 1) ? text : "").ToArray();
            selected.Add(new AuthorizedNotice(notice with { CareerItems = items }, approval.Items, approval.Reference));
        }

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES (@Source) ON CONFLICT DO NOTHING
            """, new { Source }, transaction, cancellationToken: token));
        var currentRevision = await BiographyAnalysisCollections.RecordCaptureAsync(connection, transaction, Source, collectedAt, token);
        if (currentRevision is not { } revision)
            return new SnapshotResult(null, 0, "superseded", 0);
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured || selected.Count != notices.Count)
            return await FinishCaptureAsync("transfer-pending");

        var edition = EditionHash(selected, received, indexSha256, gone, destination);
        var existing = await BiographyAnalysisCollections.FindPublishedAsync(connection, transaction, Source,
            CollectionKey, CollectionVersion, revision, edition, token);
        if (existing is { } batchId)
            return await FinishCaptureAsync("unchanged", batchId);

        var byUrl = selected.ToDictionary(item => item.Notice.Document.Url, StringComparer.Ordinal);
        // A notice can return after a 410. Its historical withdrawal keys still restrict transfer.
        var prior = await ReadPriorAsync(connection, transaction, revision, token, byUrl.Keys.ToArray());
        var aliases = selected.ToDictionary(item => item.Notice.Document.Url, item => NoticeAliases(item.Notice), StringComparer.Ordinal);
        foreach (var row in prior)
        {
            if (gone.Contains(row.Url, StringComparer.Ordinal))
                continue;
            var covered = byUrl.TryGetValue(row.Url, out var notice) && UsesApprovedItems(row.Locator, notice);
            if (row.Public && (!covered || row.Acronym is not null && !UsesApprovedItems(row.OrganizationLocator, notice!)))
                return await FinishCaptureAsync("preserved-current-edition");
            if (covered)
                aliases[row.Url].UnionWith(row.Aliases.Cast<string>());
        }

        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT knowledge.document_analysis_withdrawn(@Source, NULL, @CollectionKey, @Contract, NULL, NULL, @keys)
                """, new { Source, CollectionKey, Contract, keys = aliases.Values.SelectMany(set => set).Distinct().ToArray() },
                transaction, cancellationToken: token)))
            return await FinishCaptureAsync("withdrawn");

        var collection = CollectionDocument(collectedAt, Convert.ToHexStringLower(Hash(new { edition, revision })));
        var collectionId = await BiographyAnalysisCollections.StageParentAsync(connection, transaction, Source, collection, token);

        var members = new List<CaptureMember>(selected.Count);
        var queued = false;
        foreach (var item in selected)
        {
            var sourceDocument = item.Notice.Document;
            var requestKey = NoticeKey(sourceDocument.ExternalId);
            var fingerprint = NoticeFingerprint(collectionId, requestKey);
            var notice = new ObservationDocument(requestKey, Contract, sourceDocument.Producer, sourceDocument.Title,
                sourceDocument.Url, sourceDocument.License, collectedAt, null, Convert.ToHexStringLower(fingerprint));
            var capture = new NoticeCapture(collectionId, item, aliases[sourceDocument.Url].Order(StringComparer.Ordinal).ToArray());
            var staged = await DocumentAnalysisStore.QueueCapturedDocumentAsync(connection, transaction, Source, notice, fingerprint,
                null, token, analysisInput: JsonSerializer.Serialize(capture));
            members.Add(new CaptureMember(staged.Id, requestKey));
            queued |= staged.Outcome == "analysis-queued";
        }

        await BiographyAnalysisCollections.WriteMembersAsync(connection, transaction, collectionId,
            JsonSerializer.Serialize(new Capture(revision, edition, received, indexSha256, members.ToArray(), gone)), token);
        return await FinishCaptureAsync(queued ? "analysis-queued" : "unchanged");

        async Task<SnapshotResult> FinishCaptureAsync(string outcome, Guid? batchId = null)
        {
            var keep = outcome is "analysis-queued" || outcome == "unchanged" && batchId is null
                ? selected.Select(item => NoticeKey(item.Notice.Document.ExternalId)).ToArray() : [];
            await BiographyAnalysisCollections.InvalidateOlderRequestsAsync(connection, transaction, Source,
                "ecologie-capture-changed", collectedAt, keep, batchId, token);
            if (lease is not null)
                await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
            await transaction.CommitAsync(token);
            return new SnapshotResult(batchId, revision, outcome, 0);
        }
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured)
            return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));

        BiographyAnalysisChild? captured;
        BiographyAnalysisParent? parent;
        NoticeCapture selected;
        NoticeCapture[] children;
        Capture collection;
        string[] requestKeys;
        long[] inputIds;
        PriorPosition[] prior;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            captured = await BiographyAnalysisCollections.ReadChildAsync(connection, claim, InputVersion, token);
            if (captured is { Published: true, Input: not null })
                return new EnrichmentResult("documented");
            if (captured?.Input is null)
                return new EnrichmentResult("withdrawn");
            selected = ReadCapture<NoticeCapture>(captured.Input);
            if (!IsAuthorized(selected.Selected))
                return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));

            parent = await BiographyAnalysisCollections.ReadParentAsync(connection, Source, CollectionKey, CollectionInputVersion,
                selected.CollectionId, token);
            if (parent?.Input is null)
                return new EnrichmentResult("superseded");
            collection = ReadCapture<Capture>(parent.Input);
            if (!collection.Members.Any(member => (member.InputId, member.RequestKey) == (claim.InputRevision, claim.RequestKey)) ||
                captured.Sha256 != Convert.ToHexStringLower(NoticeFingerprint(selected.CollectionId, claim.RequestKey)) ||
                parent.Sha256 != Convert.ToHexStringLower(Hash(new { edition = collection.Edition, revision = collection.Basis })))
                return new EnrichmentResult("superseded");
            requestKeys = collection.Members.Select(member => member.RequestKey).ToArray();
            inputIds = collection.Members.Select(member => member.InputId).ToArray();
            var payloads = await BiographyAnalysisCollections.ReadMembersAsync(connection, Source, InputVersion, requestKeys,
                inputIds, token);
            children = payloads.Select(ReadCapture<NoticeCapture>).ToArray();
            if (!IsAuthorizedCollection(selected.CollectionId, collection, children, destination))
                return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));

            prior = await ReadPriorAsync(connection, null, collection.Basis, token);
        }

        var previous = prior.Where(row => row.Public).ToLookup(row => row.Url, StringComparer.Ordinal);
        EcologieBiographyCase MakeCase(AuthorizedNotice item) =>
            new(item.Notice, item.Items, previous[item.Notice.Document.Url].Select(row => row.ToPosition(item.Notice.Id)).ToArray());
        var current = MakeCase(selected.Selected);
        OpenAiRequest? request;
        try
        {
            request = EcologieBiographyReading.Prepare(responses, [current], destination);
        }
        catch (InvalidDataException)
        {
            return new EnrichmentResult("preserved-current-edition");
        }

        if (request is null)
            return new EnrichmentResult("input-too-large");

        var reuseKey = ReuseKey(selected.Selected, request, destination);
        var document = CollectionDocument(parent.CollectedAt, parent.Sha256);
        var input = new DocumentAnalysisInput(reuseKey, MobilityResponsesClient.Model, Contract, "1", "1",
            null, default, captured.Url, captured.Sha256, Contract, MaySubmit: !string.IsNullOrWhiteSpace(destination.Key),
            InputDocumentId: claim.InputRevision, DocumentAliases: selected.Aliases, DocumentaryInput: Convert.FromHexString(captured.Sha256),
            ExpectedSourceRevision: collection.Basis);
        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(request),
            async (attempt, response, cancellationToken) =>
            {
                var profiles = new List<BiographyProfile>();
                BiographyAnalysisReady[]? ready;
                try
                {
                    EcologieBiographyReading.Read(response, [current]);
                    ready = await BiographyAnalysisCollections.ReadyNoticesAsync(dataSource, Source, requestKeys, inputIds,
                        cancellationToken);
                    if (ready is null)
                        return new EnrichmentResult("notice-recorded");

                    var selections = ready.Select(entry => ReadCapture<NoticeCapture>(entry.Input)).ToArray();
                    if (!IsAuthorizedCollection(selected.CollectionId, collection, selections, responses.CaptureDestination()))
                        return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));
                    foreach (var (entry, notice) in ready.Zip(selections))
                    {
                        var @case = MakeCase(notice.Selected);
                        var expected = EcologieBiographyReading.Prepare(responses, [@case], destination);
                        if (expected is null || entry.ReuseKey != ReuseKey(notice.Selected, expected, destination))
                            return new EnrichmentResult("superseded");
                        profiles.AddRange(EcologieBiographyReading.Read(entry.Response, [@case]));
                    }
                }
                catch (InvalidDataException)
                {
                    return new EnrichmentResult("analysis-invalid-response");
                }

                try
                {
                    var snapshot = CanonicalBiographyObservations.Build(Source,
                        new BiographyCollection(profiles, collection.Received, collection.IndexSha256), document.CollectedAt,
                        document.Producer, document.Title, document.Url, document.License, cancellationToken, document);
                    var members = ready.Select(entry => new BiographyAnalysisMember(entry.RequestKey, entry.InputId,
                        entry.Generation, entry.AttemptId, entry.Response)).ToArray();
                    var accepted = await snapshots.AcceptBiographyAnalysisAsync(snapshot, claim,
                        input, attempt.Id, response, selected.CollectionId, members, collection.Gone ?? [], cancellationToken);
                    return new EnrichmentResult(accepted.Outcome is "accepted" or "unchanged" ? "documented" : accepted.Outcome);
                }
                catch (InvalidDataException)
                {
                    return new EnrichmentResult("preserved-current-edition");
                }
            }, token, destination, () => destination == responses.CaptureDestination() &&
                IsAuthorizedCollection(selected.CollectionId, collection, children, destination));
    }

    private bool IsAuthorizedCollection(long collectionId, Capture collection, IReadOnlyList<NoticeCapture> children,
        ResponsesDestination destination)
    {
        var gone = collection.Gone ?? [];
        return destination.IsConfigured && children.Count + gone.Length == collection.Received && children.Count == collection.Members.Length &&
            children.All(child => child.CollectionId == collectionId && IsAuthorized(child.Selected) &&
                !gone.Contains(child.Selected.Notice.Document.Url, StringComparer.Ordinal)) &&
            collection.Edition == EditionHash(children.Select(child => child.Selected).ToArray(),
                collection.Received, collection.IndexSha256, gone, destination);
    }

    private static string ReuseKey(AuthorizedNotice selected, OpenAiRequest request, ResponsesDestination destination) =>
        Convert.ToHexStringLower(Hash(new
        {
            Contract, destination.Region, ProjectId = destination.Project, selected.Authorization, Request = request.ComputeSha256()
        }));

    private bool IsAuthorized(AuthorizedNotice item) => FindApproval(item.Notice) is { } approval &&
        approval.Reference == item.Authorization && approval.Items.SequenceEqual(item.Items);

    private static HashSet<string> NoticeAliases(EcologieBiographyConnector.Notice notice)
    {
        var document = notice.Document;
        return new HashSet<string>(StringComparer.Ordinal)
        {
            "document:" + CollectionKey, "document:" + EcologieBiographyConnector.Index.AbsoluteUri,
            "document:" + document.ExternalId, "document:" + document.Id, "document:" + document.Url,
            "observation:biographies:person:" + notice.Id
        };
    }

    private static string NoticeKey(string externalId) => Source + ":notice:" + externalId;
    private static byte[] NoticeFingerprint(long collectionId, string requestKey) => Hash(new { collectionId, requestKey });

    private static T ReadCapture<T>(string payload) where T : class => JsonSerializer.Deserialize<T>(payload)
        ?? throw new InvalidDataException("La capture des biographies est vide.");

    private Approval? FindApproval(EcologieBiographyConnector.Notice notice)
    {
        var entries = configuration.GetSection(Approvals).GetChildren()
            .Where(item => string.Equals(item["ApprovedSha256"], notice.Document.Sha256, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (entries is not [var entry] || entry["TransferAuthorization"] is not { } reference ||
            string.IsNullOrWhiteSpace(reference) || entry.GetSection("Items").Get<int[]>() is not { Length: > 0 } items ||
            items.Any(index => index < 1 || index > notice.CareerItems.Count) || items.Distinct().Count() != items.Length)
            return null;
        return new Approval(items.Order().ToArray(), reference);
    }

    private static string EditionHash(IReadOnlyList<AuthorizedNotice> notices, int received, string indexSha256,
        string[] gone, ResponsesDestination destination)
    {
        var edition = new
        {
            Contract, destination.Region, ProjectId = destination.Project, received, indexSha256,
            notices = notices.Select(item => new
            {
                item.Notice.Document.Url, item.Notice.Document.Sha256, item.Items, item.Authorization
            }).OrderBy(item => item.Url, StringComparer.Ordinal)
        };
        // Keep the fingerprint of collections captured before the connector recorded HTTP 410 notices.
        return Convert.ToHexStringLower(gone.Length == 0 ? Hash(edition) : Hash(new { edition, gone }));
    }

    private static ObservationDocument CollectionDocument(DateTimeOffset collectedAt, string sha256) =>
        new(CollectionKey, CollectionVersion, EcologieBiographyConnector.Producer, "Collection des notices vérifiées dans l’index des ministres",
            EcologieBiographyConnector.Index.AbsoluteUri, EcologieBiographyConnector.License, collectedAt, null, sha256);

    private static bool UsesApprovedItems(string locator, AuthorizedNotice notice)
    {
        var items = CareerItem().Matches(locator);
        return locator.StartsWith(notice.Notice.Section + ", élément ", StringComparison.Ordinal) && items.Count > 0 &&
            items.All(match => int.TryParse(match.Groups[1].Value, out var number) && notice.Items.Contains(number));
    }

    [GeneratedRegex(@"(?:\A|\n)[^\n]+, élément ([0-9]+)(?:, proposition [0-9]+)?(?=\n|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex CareerItem();

    private static byte[] Hash<T>(T value) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value));

    private static async Task<PriorPosition[]> ReadPriorAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long revision, CancellationToken token, string[]? historyUrls = null) =>
        (await connection.QueryAsync<PriorPosition>(new CommandDefinition("""
            SELECT document.url, proof.locator, role.title, role.effective_from_raw AS StartsAt, role.effective_to_raw AS EndsAt,
                   role.position_kind AS PositionKind, organization.source_entity_id AS OrganizationKey,
                   organization.display_name AS OrganizationName, organization.original_type AS OrganizationType, organization.sector,
                   organization.acronym, organization_proof.locator AS OrganizationLocator,
                   (batch.revision = @revision AND EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id))) AS Public,
                   ARRAY(SELECT scope || ':' || external_id
                       FROM ingestion.observation_withdrawal_key
                       WHERE observation_id IN (proof.id, organization_proof.id, person.observation_id)
                       UNION SELECT 'observation:' || proof.external_id
                       UNION SELECT 'observation:' || proof.source_record_id WHERE proof.source_record_id IS NOT NULL
                       UNION SELECT 'observation:' || organization_proof.external_id
                       UNION SELECT 'observation:' || organization_proof.source_record_id
                            WHERE organization_proof.source_record_id IS NOT NULL
                       UNION SELECT 'observation:' || group_key FROM ingestion.observation_exclusion_group
                            WHERE observation_id IN (proof.id, organization_proof.id, person.observation_id)
                       UNION SELECT 'group:' || group_key FROM ingestion.observation_exclusion_group
                            WHERE observation_id IN (proof.id, organization_proof.id, person.observation_id)) AS Aliases
            FROM ingestion.batch AS batch
            JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
            JOIN ingestion.observation AS proof ON proof.id = role.observation_id
            JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
            JOIN ingestion.document AS document ON document.id = linked.document_id
            JOIN ingestion.organization_observation AS organization
              ON (organization.batch_id, organization.source_entity_id) = (role.batch_id, role.organization_key)
            JOIN ingestion.observation AS organization_proof ON organization_proof.id = organization.observation_id
            JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
            WHERE batch.source = @Source AND (batch.revision = @revision OR
                (batch.revision < @revision AND document.url = ANY (@historyUrls)))
            ORDER BY proof.id
            """, new { Source, revision, historyUrls = historyUrls ?? [] }, transaction, cancellationToken: token))).ToArray();

    private sealed record Approval(int[] Items, string Reference);
    private sealed record AuthorizedNotice(EcologieBiographyConnector.Notice Notice, int[] Items, string Authorization);
    private sealed record Capture(long Basis, string Edition, int Received, string IndexSha256, CaptureMember[] Members,
        string[]? Gone = null);
    private sealed record CaptureMember(long InputId, string RequestKey);
    private sealed record NoticeCapture(long CollectionId, AuthorizedNotice Selected, string[] Aliases);
    private sealed record PriorPosition(string Url, string Locator, string Title, string? StartsAt, string? EndsAt,
        string PositionKind, string OrganizationKey, string OrganizationName, string OrganizationType, string Sector,
        string? Acronym, string OrganizationLocator, bool Public, Array Aliases)
    {
        public BiographyPosition ToPosition(string profileId)
        {
            var prefix = $"biographies:org:{profileId}:";
            if (!OrganizationKey.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("La clé d’organisme de la notice est invalide.");
            var organizationId = OrganizationKey[prefix.Length..];
            var sectorSuffix = $":sector:{Sector}";
            if (organizationId.EndsWith(sectorSuffix, StringComparison.Ordinal))
                organizationId = organizationId[..^sectorSuffix.Length];
            var (id, group, legacy) = EcologieBiographyConnector.RoleIds(organizationId, Title, StartsAt, EndsAt);
            return new BiographyPosition(id, organizationId, OrganizationName, OrganizationType, Title, Sector, StartsAt, EndsAt, Locator)
            {
                Kind = PositionKind switch { "elected_mandate" => "mandate", "management" => "management", "professional" => "professional", _ => null },
                GroupId = group, LegacyId = legacy, OrganizationAcronym = Acronym,
                OrganizationAcronymLocator = Acronym is null ? null : OrganizationLocator.Split('\n')[^1]
            };
        }
    }
}
