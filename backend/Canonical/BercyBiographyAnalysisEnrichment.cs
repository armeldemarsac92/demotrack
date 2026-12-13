using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class BercyBiographyAnalysisEnrichment(BercyBiographyConnector connector, IConfiguration configuration,
    MobilityResponsesClient responses, DocumentResponsesRun reading, SnapshotStore snapshots,
    NpgsqlDataSource dataSource, TimeProvider clock) : IEnrichmentProvider
{
    internal const string Source = BercyBiographyConnector.Source;
    internal const string CollectionKey = Source + ":collection";
    internal const string CollectionVersion = "bercy-biography-collection-v1";
    private const string Contract = BercyBiographyReading.Contract;
    private const string NoticeInputVersion = "analysis-input:" + Contract;
    private const string CaptureChanged = "bercy-capture-changed";
    private const string Approvals = "Canonical:BercyReading:Authorizations";
    private static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public string Kind => Source;
    internal bool HasAuthorizations => configuration.GetSection(Approvals).GetChildren().Any();

    public async Task<SnapshotResult> QueueAsync(CollectionLease? lease, CancellationToken token)
    {
        if (lease is not null && (lease.Source != Source || lease.Selector.Length != 0))
            throw new ArgumentException("Le bail ne correspond pas à la collecte des communiqués de Bercy.", nameof(lease));
        var collectedAt = clock.GetUtcNow();
        var (publications, received) = await connector.CaptureAsync(token);
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES (@Source) ON CONFLICT DO NOTHING
            """, new { Source }, transaction, cancellationToken: token));
        var active = await BiographyAnalysisCollections.RecordCaptureAsync(connection, transaction, Source, collectedAt, token);
        if (active is not { } revision)
            return new SnapshotResult(null, 0, "superseded", 0);

        var destination = responses.CaptureDestination();
        if (publications.Count == 0 || !destination.IsConfigured ||
            publications.Select(p => p.ExternalId).Distinct(StringComparer.Ordinal).Count() != publications.Count ||
            publications.Select(p => BercyBiographyConnector.PermalinkKey(p.Url)).Distinct(StringComparer.Ordinal).Count() != publications.Count ||
            publications.Any(p => p.PublishedAt > collectedAt))
            return await FinishAsync("transfer-pending");

        var (selected, issue) = await PrepareEditionAsync(connection, transaction, publications, collectedAt, revision, token);
        if (issue is not null)
            return await FinishAsync(issue);
        if (selected.Length == 0)
            return await FinishAsync("withdrawn");

        var edition = EditionHash(selected, received, destination);
        var dueOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(collectedAt, Paris).DateTime);
        var published = await BiographyAnalysisCollections.FindPublishedAsync(connection, transaction, Source,
            CollectionKey, CollectionVersion, revision, edition, token, dueOn);
        if (published is { } batchId)
            return await FinishAsync("unchanged", batchId: batchId);

        var document = CollectionDocument(collectedAt, CollectionHash(edition, revision));
        var parent = await BiographyAnalysisCollections.StageParentAsync(connection, transaction, Source, document, token);

        var members = new List<CaptureMember>(selected.Length);
        var queued = false;
        foreach (var item in selected)
        {
            var url = item.Notice.Document.Url;
            var key = NoticeKey(item.Notice.Document.ExternalId);
            var fingerprint = NoticeFingerprint(parent, key);
            var notice = new ObservationDocument(key, Contract, document.Producer, item.Notice.Document.Title,
                url, document.License, collectedAt, null, Convert.ToHexStringLower(fingerprint));
            var captured = await DocumentAnalysisStore.QueueCapturedDocumentAsync(connection, transaction, Source, notice,
                fingerprint, null, token, analysisInput: JsonSerializer.Serialize(new NoticeCapture(parent, item, item.Aliases)));
            if (captured.Outcome == "withdrawn")
                return new SnapshotResult(null, revision, "preserved-current-edition", 0);
            members.Add(new CaptureMember(captured.Id, key));
            queued |= captured.Outcome == "analysis-queued";
        }

        await BiographyAnalysisCollections.WriteMembersAsync(connection, transaction, parent,
            JsonSerializer.Serialize(new Capture(revision, edition, received, members.ToArray())), token);
        return await FinishAsync(queued ? "analysis-queued" : "unchanged", members.Select(member => member.RequestKey).ToArray());

        async Task<SnapshotResult> FinishAsync(string outcome, string[]? keep = null, Guid? batchId = null)
        {
            await BiographyAnalysisCollections.InvalidateOlderRequestsAsync(connection, transaction, Source, CaptureChanged,
                collectedAt, keep ?? [], batchId, token);
            if (lease is not null)
                await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
            await transaction.CommitAsync(token);
            return new SnapshotResult(batchId, revision, outcome, 0);
        }
    }

    private async Task<(ApprovedNotice[] Notices, string? Issue)> PrepareEditionAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IReadOnlyList<BercyBiographyConnector.Publication> publications,
        DateTimeOffset collectedAt, long revision, CancellationToken token)
    {
        var keys = publications.Select(p => BercyBiographyConnector.PublicationKey(p.ExternalId)).ToArray();
        var permalinks = publications.Select(p => BercyBiographyConnector.PermalinkKey(p.Url)).ToArray();
        var withdrawalReferences = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT external_id
            FROM ingestion.withdrawal
            WHERE source = @Source AND scope = 'document'
            """, new { Source }, transaction, cancellationToken: token));
        var withdrawnKeys = withdrawalReferences.Where(key => key.StartsWith("publication:", StringComparison.Ordinal))
            .Select(key => key["publication:".Length..]).ToHashSet(StringComparer.Ordinal);
        foreach (var id in withdrawalReferences.Where(key => key.Length is > 0 and <= 10 && key.All(char.IsAsciiDigit)))
            withdrawnKeys.Add(BercyBiographyConnector.PublicationKey(id));
        var registered = (await connection.QueryAsync<RegisteredPublication>(new CommandDefinition("""
            SELECT publication_key AS PublicationKey, permalink_key AS PermalinkKey FROM ingestion.bercy_publication_permalink
            """, transaction: transaction, cancellationToken: token))).ToArray();
        var captured = permalinks.Zip(keys).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal);
        if (registered.Any(row => !withdrawnKeys.Contains(row.PublicationKey) && !keys.Contains(row.PublicationKey, StringComparer.Ordinal)
                || captured.TryGetValue(row.PermalinkKey, out var key) && key != row.PublicationKey))
            return ([], "preserved-current-edition");

        var previous = await ReadPreviousAsync(connection, transaction, revision, token);
        var selected = new List<ApprovedNotice>(publications.Count);
        foreach (var (publication, key) in publications.Zip(keys))
        {
            if (withdrawnKeys.Contains(key))
                continue;
            var approval = FindApproval(publication.ExternalId, publication.Sha256);
            if (approval is null || SelectPassages(publication, approval.Passages) is not { Length: > 0 } passages)
                return ([], "transfer-pending");
            var document = new SourceDocument(Source + ":notice:" + publication.ExternalId + ":" + publication.Sha256,
                BercyBiographyConnector.Producer, "Communiqués de nomination", publication.ExternalId,
                publication.Url, publication.Title, collectedAt.ToString("O"), publication.PublishedAt.ToString("yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture), publication.ExternalId, "", publication.Sha256);
            var prior = previous.GetValueOrDefault(publication.ExternalId);
            var notice = new BercyBiographyNotice(document, passages);
            var reusable = prior?.Capture is { } payload &&
                JsonSerializer.Deserialize<NoticeCapture>(payload) is { } former &&
                SameInput(former.Selected, notice, approval) ? former.Selected : null;
            var aliases = DocumentAliases(publication, key, registered, prior);
            if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT knowledge.document_analysis_withdrawn(@Source, NULL, @requestKey, @Contract, NULL, NULL, @aliases)
                    """, new { Source, requestKey = NoticeKey(publication.ExternalId), Contract, aliases },
                    transaction, cancellationToken: token)))
                return ([], "preserved-current-edition");
            selected.Add(new ApprovedNotice(notice, approval, reusable is not null ? reusable.Prior : prior?.ToAppointment(), aliases));
        }
        return (selected.ToArray(), null);
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var destination = responses.CaptureDestination();
        if (!destination.IsConfigured)
            return TransferPending();

        BiographyAnalysisParent? parent;
        NoticeCapture selected;
        Capture collection;
        NoticeCapture[] children;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            var row = await BiographyAnalysisCollections.ReadChildAsync(connection, claim, NoticeInputVersion, token);
            if (row?.Input is null)
                return new EnrichmentResult("withdrawn");
            if (row.Published)
                return new EnrichmentResult("documented");
            selected = ReadCapture<NoticeCapture>(row.Input);
            if (row.Sha256 != Convert.ToHexStringLower(NoticeFingerprint(selected.CollectionId, claim.RequestKey)))
                return new EnrichmentResult("superseded");
            parent = await BiographyAnalysisCollections.ReadParentAsync(connection, Source, CollectionKey,
                "analysis-input:" + CollectionVersion, selected.CollectionId, token);
            if (parent?.Input is null)
                return new EnrichmentResult("superseded");
            collection = ReadCapture<Capture>(parent.Input);
            if (!collection.Members.Contains(new CaptureMember(claim.InputRevision, claim.RequestKey)) ||
                parent.Sha256 != CollectionHash(collection.Edition, collection.Basis))
                return new EnrichmentResult("superseded");

            var all = await BiographyAnalysisCollections.ReadMembersAsync(connection, Source, NoticeInputVersion,
                RequestKeys(collection), InputIds(collection), token);
            children = all.Select(ReadCapture<NoticeCapture>).ToArray();
        }

        if (!IsAuthorizedCollection(selected.CollectionId, collection, children, destination))
            return TransferPending();
        var item = selected.Selected;
        var request = Prepare(item);
        if (request is null)
            return new EnrichmentResult("input-too-large");
        var fingerprint = NoticeFingerprint(selected.CollectionId, claim.RequestKey);
        var input = new DocumentAnalysisInput(ReuseKey(item, request, destination), MobilityResponsesClient.Model,
            Contract, "1", "1", null, default, item.Notice.Document.Url, Convert.ToHexStringLower(fingerprint), Contract,
            MaySubmit: !string.IsNullOrWhiteSpace(destination.Key), InputDocumentId: claim.InputRevision,
            DocumentAliases: selected.Aliases, DocumentaryInput: fingerprint, ExpectedSourceRevision: collection.Basis);

        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(request),
            async (attempt, response, cancellationToken) =>
            {
                BiographyAnalysisReady[]? ready;
                var profiles = new List<BiographyProfile>();
                try
                {
                    BercyBiographyReading.Read(response, item.Notice, item.Prior, parent.CollectedAt);
                    ready = await BiographyAnalysisCollections.ReadyNoticesAsync(dataSource, Source,
                        RequestKeys(collection), InputIds(collection), cancellationToken);
                    if (ready is null)
                        return new EnrichmentResult("notice-recorded");

                    var captures = ready.Select(entry => ReadCapture<NoticeCapture>(entry.Input)).ToArray();
                    var current = responses.CaptureDestination();
                    if (destination != current || !IsAuthorizedCollection(selected.CollectionId, collection, captures, current))
                        return TransferPending();
                    foreach (var (entry, notice) in ready.Zip(captures))
                    {
                        var expected = Prepare(notice.Selected);
                        if (expected is null || entry.ReuseKey != ReuseKey(notice.Selected, expected, destination))
                            return new EnrichmentResult("superseded");
                        var profile = BercyBiographyReading.Read(entry.Response, notice.Selected.Notice, notice.Selected.Prior, parent.CollectedAt);
                        if (profile is not null)
                            profiles.Add(profile);
                    }
                }
                catch (InvalidDataException)
                {
                    return new EnrichmentResult("analysis-invalid-response");
                }
                try
                {
                    var document = CollectionDocument(parent.CollectedAt, parent.Sha256);
                    var snapshot = CanonicalBiographyObservations.Build(Source,
                        new BiographyCollection(profiles, collection.Received), document.CollectedAt, document.Producer,
                        document.Title, document.Url, document.License, cancellationToken, document);
                    var members = ready.Select(member => new BiographyAnalysisMember(member.RequestKey, member.InputId,
                        member.Generation, member.AttemptId, member.Response)).ToArray();
                    var accepted = await snapshots.AcceptBiographyAnalysisAsync(snapshot, claim, input, attempt.Id, response,
                        selected.CollectionId, members, [], cancellationToken);
                    return new EnrichmentResult(accepted.Outcome is "accepted" or "unchanged" ? "documented" : accepted.Outcome);
                }
                catch (InvalidDataException)
                {
                    return new EnrichmentResult("preserved-current-edition");
                }
            }, token, destination,
            () => destination == responses.CaptureDestination() && IsAuthorizedCollection(selected.CollectionId, collection, children, destination));

        OpenAiRequest? Prepare(ApprovedNotice notice) =>
            BercyBiographyReading.Prepare(responses, notice.Notice, notice.Prior, destination);
    }

    private Approval? FindApproval(string id, string sha256)
    {
        var entry = configuration.GetSection(Approvals).GetSection(id);
        if (!string.Equals(entry["ApprovedSha256"], sha256, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(entry["TransferAuthorization"]) || entry.GetSection("Passages").Get<Passage[]>() is not { Length: > 0 } passages)
            return null;
        return new Approval(entry["TransferAuthorization"]!,
            passages.OrderBy(passage => passage.Paragraph).ThenBy(passage => passage.From).ToArray());
    }

    private static BercyBiographyConnector.Paragraph[]? SelectPassages(BercyBiographyConnector.Publication publication,
        IReadOnlyList<Passage> selection)
    {
        var source = publication.Paragraphs.ToDictionary(paragraph => paragraph.Number);
        var selected = new List<BercyBiographyConnector.Paragraph>();
        foreach (var group in selection.GroupBy(passage => passage.Paragraph))
        {
            if (!source.TryGetValue(group.Key, out var paragraph))
                return null;
            var excerpts = new List<string>();
            var previous = 0;
            foreach (var part in group)
            {
                if (part.From < previous || part.From >= part.To || part.To > paragraph.Text.Length ||
                    char.IsLowSurrogate(paragraph.Text[part.From]) ||
                    part.To < paragraph.Text.Length && char.IsLowSurrogate(paragraph.Text[part.To]))
                    return null;
                excerpts.Add(paragraph.Text[part.From..part.To]);
                previous = part.To;
            }
            selected.Add(new BercyBiographyConnector.Paragraph(group.Key, string.Join('\n', excerpts)));
        }
        return selected.ToArray();
    }

    private bool IsAuthorizedCollection(long parent, Capture collection, NoticeCapture[] children, ResponsesDestination destination) =>
        children.Length == collection.Members.Length && children.All(child =>
            child.CollectionId == parent && FindApproval(child.Selected.Notice.Document.ExternalId, child.Selected.Notice.Document.Sha256) is { } approval
            && SameApproval(approval, child.Selected.Approval)) &&
        collection.Edition == EditionHash(children.Select(child => child.Selected).ToArray(), collection.Received, destination);

    private static bool SameInput(ApprovedNotice previous, BercyBiographyNotice notice, Approval approval) =>
        previous.Notice.Document.Sha256 == notice.Document.Sha256 && previous.Notice.Document.Url == notice.Document.Url &&
        previous.Notice.Paragraphs.SequenceEqual(notice.Paragraphs) && SameApproval(previous.Approval, approval);

    private static bool SameApproval(Approval left, Approval right) =>
        left.Reference == right.Reference && left.Passages.SequenceEqual(right.Passages);

    private static string[] DocumentAliases(BercyBiographyConnector.Publication publication, string publicationKey,
        RegisteredPublication[] registered, PriorRow? previous) =>
        new[]
        {
            "document:" + publication.ExternalId, "document:" + publication.Url,
            "document:publication:" + publicationKey, "document:permalink:" + BercyBiographyConnector.PermalinkKey(publication.Url),
            "document:" + CollectionKey, "document:" + BercyBiographyConnector.Index.AbsoluteUri,
            "observation:biographies:person:bercy-nomination-" + publication.ExternalId,
            "observation:biographies:position:bercy-nomination-" + publication.ExternalId + ":nomination"
        }.Concat(registered.Where(row => row.PublicationKey == publicationKey).Select(row => "document:permalink:" + row.PermalinkKey))
         .Concat(previous?.WithdrawalAliases.Cast<string>() ?? [])
         .Concat(previous?.OrganizationKey is { } organization ? ["observation:" + organization] : [])
         .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static async Task<Dictionary<string, PriorRow>> ReadPreviousAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long revision, CancellationToken token)
    {
        var rows = await connection.QueryAsync<PriorRow>(new CommandDefinition("""
            SELECT notice.external_id AS ExternalId, notice.sha256, person.given_name AS GivenName, person.family_name AS FamilyName,
                   identity.locator AS IdentityLocator, proof.locator AS PositionLocator, role.title,
                   role.effective_from_raw AS StartsAt, role.effective_to_raw AS EndsAt, role.organization_key AS OrganizationKey,
                   employer.display_name AS OrganizationName, employer.original_type AS OrganizationType, employer.sector,
                   organization.locator AS OrganizationLocator, authorized.capture,
                   EXISTS (SELECT FROM ingestion.public_observation WHERE id = identity.id) AS IdentityPublic,
                   EXISTS (SELECT FROM ingestion.public_observation WHERE id = proof.id) AS PositionPublic,
                   ARRAY(
                       SELECT DISTINCT withdrawal.scope || ':' || withdrawal.external_id
                       FROM ingestion.observation_withdrawal_key AS withdrawal
                       WHERE withdrawal.observation_id IN (identity.id, proof.id, organization.id)
                   ) AS WithdrawalAliases
            FROM ingestion.batch AS batch
            JOIN ingestion.person_observation AS person ON person.batch_id = batch.id
            JOIN ingestion.observation AS identity ON identity.id = person.observation_id
            JOIN ingestion.observation_document AS linked ON linked.observation_id = identity.id
            JOIN ingestion.document AS notice ON notice.id = linked.document_id AND notice.source = @Source
            LEFT JOIN ingestion.observation AS proof
              ON proof.batch_id = batch.id AND proof.external_id = 'biographies:position:bercy-nomination-' || notice.external_id || ':nomination'
            LEFT JOIN ingestion.position_observation AS role ON role.observation_id = proof.id
            LEFT JOIN ingestion.organization_observation AS employer
              ON employer.batch_id = batch.id AND employer.source_entity_id = role.organization_key
            LEFT JOIN ingestion.observation AS organization ON organization.id = employer.observation_id
            LEFT JOIN LATERAL (
                SELECT input.analysis_input::text AS capture
                FROM knowledge.document_analysis_binding AS binding
                JOIN ingestion.document AS input ON input.id = binding.input_document_id
                WHERE binding.admitted_batch_id = batch.id AND binding.kind = @Source AND binding.withdrawn_at IS NULL
                  AND binding.request_key = @Source || ':notice:' || notice.external_id
                  AND input.analysis_input IS NOT NULL
                ORDER BY binding.admitted_at DESC LIMIT 1
            ) AS authorized ON true
            WHERE (batch.source,batch.revision) = (@Source,@revision)
            """, new { Source, revision }, transaction, cancellationToken: token));
        return rows.ToDictionary(row => row.ExternalId, StringComparer.Ordinal);
    }

    private static string EditionHash(ApprovedNotice[] notices, int received, ResponsesDestination destination) =>
        Convert.ToHexStringLower(Hash(new
        {
            Contract, destination.Region, Project = destination.Project, received,
            Notices = notices.OrderBy(item => item.Notice.Document.ExternalId, StringComparer.Ordinal).Select(item => new
            {
                item.Notice.Document.ExternalId, item.Notice.Document.Url, item.Notice.Document.Sha256,
                item.Notice.Document.Title, item.Notice.Document.PublishedAt,
                item.Notice.Paragraphs, item.Approval, item.Prior
            })
        }));

    private static string ReuseKey(ApprovedNotice item, OpenAiRequest request, ResponsesDestination destination) =>
        Convert.ToHexStringLower(Hash(new
        {
            Contract, destination.Region, Project = destination.Project, item.Notice.Document.ExternalId,
            item.Notice.Document.Sha256, item.Approval.Reference, Request = request.ComputeSha256()
        }));

    private static ObservationDocument CollectionDocument(DateTimeOffset collectedAt, string sha256) =>
        new(CollectionKey, CollectionVersion, BercyBiographyConnector.Producer, "Collection des communiqués vérifiables dans le flux RSS de nominations",
            BercyBiographyConnector.Index.AbsoluteUri, "", collectedAt, null, sha256);

    private static string CollectionHash(string edition, long revision) => Convert.ToHexStringLower(Hash(new { edition, revision }));
    private static string NoticeKey(string externalId) => Source + ":notice:" + externalId;
    private static byte[] NoticeFingerprint(long collectionId, string requestKey) => Hash(new { collectionId, requestKey });
    private static byte[] Hash<T>(T value) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string[] RequestKeys(Capture capture) => capture.Members.Select(member => member.RequestKey).ToArray();
    private static long[] InputIds(Capture capture) => capture.Members.Select(member => member.InputId).ToArray();
    private static EnrichmentResult TransferPending() => new("transfer-pending", TimeSpan.FromDays(1));
    private static T ReadCapture<T>(string payload) where T : class => JsonSerializer.Deserialize<T>(payload)
        ?? throw new InvalidDataException("La capture de Bercy est vide.");

    private sealed record RegisteredPublication(string PublicationKey, string PermalinkKey);
    private sealed record Passage(int Paragraph, int From, int To);
    private sealed record Approval(string Reference, Passage[] Passages);
    private sealed record ApprovedNotice(BercyBiographyNotice Notice, Approval Approval, BercyPriorAppointment? Prior, string[] Aliases);
    private sealed record Capture(long Basis, string Edition, int Received, CaptureMember[] Members);
    private sealed record CaptureMember(long InputId, string RequestKey);
    private sealed record NoticeCapture(long CollectionId, ApprovedNotice Selected, string[] Aliases);
    private sealed record PriorRow(string ExternalId, string Sha256, string GivenName, string FamilyName, string IdentityLocator,
        string? PositionLocator, string? Title, string? StartsAt, string? EndsAt, string? OrganizationKey, string? OrganizationName,
        string? OrganizationType, string? Sector, string? OrganizationLocator, string? Capture,
        bool IdentityPublic, bool PositionPublic, Array WithdrawalAliases)
    {
        internal BercyPriorAppointment? ToAppointment()
        {
            if (!IdentityPublic)
                return null;
            var prefix = $"RSS, item {ExternalId}, content:encoded, ";
            var organizationPrefix = $"biographies:org:bercy-nomination-{ExternalId}:";
            var position = !PositionPublic || Title is null || PositionLocator is null || OrganizationName is null || OrganizationType is null ||
                OrganizationKey is null || !OrganizationKey.StartsWith(organizationPrefix, StringComparison.Ordinal)
                ? null
                : new BiographyPosition("nomination", OrganizationKey[organizationPrefix.Length..], OrganizationName,
                    OrganizationType, Title, Sector ?? "unknown", StartsAt, EndsAt,
                    PositionLocator.StartsWith(prefix, StringComparison.Ordinal) ? PositionLocator[prefix.Length..] : PositionLocator)
                {
                    Kind = "management", OrganizationLocator = OrganizationLocator
                };
            return new BercyPriorAppointment(GivenName, FamilyName, Sha256, position, IdentityLocator);
        }
    }
}
