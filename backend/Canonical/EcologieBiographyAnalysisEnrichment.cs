using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class EcologieBiographyAnalysisEnrichment(EcologieBiographyConnector connector, IConfiguration configuration,
    MobilityReadingPilot project, MobilityResponsesClient responses, DocumentResponsesRun reading, SnapshotStore snapshots,
    NpgsqlDataSource dataSource, TimeProvider clock) : IEnrichmentProvider
{
    internal const string Source = EcologieBiographyConnector.Source;
    private const string CollectionKey = Source + ":collection";
    private const string Contract = EcologieBiographyReading.Contract;
    private const string InputVersion = "analysis-input:" + Contract;
    private const string Approvals = "Canonical:EcologieReading:Authorizations";

    public string Kind => Source;
    public bool Enabled => configuration.GetSection(Approvals).GetChildren().Any();

    private bool CanTransfer => project.Region is "Europe" or "Global" &&
        project.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) == true;

    public async Task<SnapshotResult> QueueAsync(CollectionLease? lease, CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var (notices, received, indexSha256) = await connector.CaptureAsync(token);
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
        var currentRevision = await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition("""
            UPDATE ingestion.source SET last_biography_capture_at = @collectedAt
            WHERE key = @Source AND (last_biography_capture_at IS NULL OR last_biography_capture_at <= @collectedAt)
            RETURNING revision
            """, new { Source, collectedAt }, transaction, cancellationToken: token));
        if (currentRevision is not { } revision)
            return new SnapshotResult(null, 0, "superseded", 0);
        if (!CanTransfer || selected.Count != received)
            return await KeepCurrentAsync("transfer-pending");

        var edition = EditionHash(selected, received, indexSha256);
        var existing = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            SELECT batch.id
            FROM ingestion.batch AS batch
            JOIN knowledge.document_analysis_binding AS binding ON binding.admitted_batch_id = batch.id
            JOIN ingestion.document AS captured ON captured.id = binding.input_document_id
            WHERE (batch.source, batch.revision) = (@Source, @revision)
              AND binding.withdrawn_at IS NULL AND captured.analysis_input->>'Edition' = @edition
            """, new { Source, revision, edition }, transaction, cancellationToken: token));
        if (existing is { } batchId)
            return await KeepCurrentAsync("unchanged", batchId);

        var prior = await ReadPriorAsync(connection, transaction, revision, token);
        var byUrl = selected.ToDictionary(item => item.Notice.Document.Url, StringComparer.Ordinal);
        var aliases = new HashSet<string>(StringComparer.Ordinal)
        {
            "document:" + CollectionKey, "document:" + EcologieBiographyConnector.Index.AbsoluteUri
        };
        foreach (var entry in selected)
        {
            var document = entry.Notice.Document;
            aliases.UnionWith(new[] { document.ExternalId, document.Id, document.Url }
                .Select(key => "document:" + key));
            aliases.Add("observation:biographies:person:" + entry.Notice.Id);
        }
        foreach (var row in prior)
        {
            var covered = byUrl.TryGetValue(row.Url, out var notice) && UsesApprovedItems(row.Locator, notice);
            if (row.Public && (!covered || row.Acronym is not null && !UsesApprovedItems(row.OrganizationLocator, notice!)))
                return await KeepCurrentAsync("preserved-current-edition");
            if (covered)
                aliases.UnionWith(row.Aliases.Cast<string>());
        }

        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT knowledge.document_analysis_withdrawn(@Source, NULL, @CollectionKey, @Contract, NULL, NULL, @keys)
                """, new { Source, CollectionKey, Contract, keys = aliases.ToArray() }, transaction, cancellationToken: token)))
            return await KeepCurrentAsync("withdrawn");

        var capture = new Capture(revision, edition, received, indexSha256, selected.ToArray(), aliases.Order(StringComparer.Ordinal).ToArray());
        var fingerprint = Hash(new { edition, revision });
        var documentInput = CollectionDocument(collectedAt, Convert.ToHexStringLower(fingerprint));
        var outcome = await DocumentAnalysisStore.QueueCapturedDocumentAsync(connection, transaction, Source, documentInput, fingerprint,
            lease, token, analysisInput: JsonSerializer.Serialize(capture));
        await transaction.CommitAsync(token);
        return new SnapshotResult(null, revision, outcome, 0);

        async Task<SnapshotResult> KeepCurrentAsync(string outcome, Guid? batchId = null)
        {
            // A later official capture can supersede an in-flight answer even if it cannot be submitted.
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.enrichment_request AS request
                SET documentary_generation = request.documentary_generation + 1,
                    outcome = 'ecologie-capture-changed', next_attempt_at = NULL,
                    continuation = NULL, lease_token = NULL, lease_expires_at = NULL,
                    analysis_budget_wait_usd = NULL, analysis_budget_wait_key = NULL
                FROM ingestion.document AS captured
                WHERE (request.kind, request.request_key) = (@Source, @CollectionKey)
                  AND (captured.source, captured.id) = (request.kind, request.input_revision)
                  AND captured.collected_at <= @collectedAt
                  AND request.outcome IS DISTINCT FROM 'documented'
                  AND request.outcome IS DISTINCT FROM 'ecologie-capture-changed'
                """, new { Source, CollectionKey, collectedAt }, transaction, cancellationToken: token));
            if (lease is not null)
                await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
            await transaction.CommitAsync(token);
            return new SnapshotResult(batchId, revision, outcome, 0);
        }
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        if (!CanTransfer || claim.RequestKey != CollectionKey)
            return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));

        CapturedRow? captured;
        PriorPosition[] prior;
        Capture capture;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            captured = await connection.QuerySingleOrDefaultAsync<CapturedRow>(new CommandDefinition("""
                SELECT document.analysis_input::text AS Input, document.collected_at AS CollectedAt, document.sha256,
                       EXISTS (
                           SELECT FROM knowledge.document_analysis_binding AS binding
                           JOIN ingestion.batch AS admitted ON admitted.id = binding.admitted_batch_id
                           JOIN ingestion.source AS active ON (active.key, active.revision) = (admitted.source, admitted.revision)
                           WHERE binding.input_document_id = document.id AND binding.withdrawn_at IS NULL
                       ) AS Published
                FROM ingestion.document AS document
                WHERE (document.id, document.source, document.external_id, document.version) =
                    (@InputRevision, @Source, @CollectionKey, @InputVersion)
                """, new { claim.InputRevision, Source, CollectionKey, InputVersion }, cancellationToken: token));
            if (captured is { Published: true, Input: not null })
                return new EnrichmentResult("documented");
            if (captured?.Input is null)
                return new EnrichmentResult("withdrawn");
            capture = JsonSerializer.Deserialize<Capture>(captured.Input)
                ?? throw new InvalidDataException("La capture de biographies est vide.");
            if (capture.Notices.Any(notice => FindApproval(notice.Notice) is not { } approval ||
                approval.Reference != notice.Authorization || !approval.Items.SequenceEqual(notice.Items))
                || capture.Edition != EditionHash(capture.Notices, capture.Received, capture.IndexSha256)
                || captured.Sha256 != Convert.ToHexStringLower(Hash(new { edition = capture.Edition, revision = capture.Basis })))
                return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));
            prior = await ReadPriorAsync(connection, null, capture.Basis, token);
        }

        var previous = prior.Where(row => row.Public).ToLookup(row => row.Url, StringComparer.Ordinal);
        var cases = capture.Notices.Select(item => new EcologieBiographyCase(item.Notice, item.Items,
            previous[item.Notice.Document.Url].Select(row => row.ToPosition(item.Notice.Id)).ToArray())).ToArray();
        OpenAiRequest? request;
        try
        {
            request = EcologieBiographyReading.Prepare(responses, cases);
        }
        catch (InvalidDataException)
        {
            return new EnrichmentResult("preserved-current-edition");
        }

        if (request is null)
            return new EnrichmentResult("input-too-large");

        var reuseKey = Convert.ToHexStringLower(Hash(new { capture.Edition, Request = request.ComputeSha256() }));
        var document = CollectionDocument(captured.CollectedAt, captured.Sha256);
        var input = new DocumentAnalysisInput(reuseKey, MobilityResponsesClient.Model, Contract, "1", "1",
            null, default, document.Url, document.Sha256, document.Version, MaySubmit: !string.IsNullOrWhiteSpace(project.ApiKey),
            InputDocumentId: claim.InputRevision, DocumentAliases: capture.Aliases, DocumentaryInput: Convert.FromHexString(captured.Sha256),
            ExpectedSourceRevision: capture.Basis);
        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(request),
            async (attempt, response, cancellationToken) =>
            {
                IReadOnlyList<BiographyProfile> profiles;
                try
                {
                    profiles = EcologieBiographyReading.Read(response, cases);
                }
                catch (InvalidDataException)
                {
                    return new EnrichmentResult("analysis-invalid-response");
                }

                try
                {
                    var snapshot = CanonicalBiographyObservations.Build(Source,
                        new BiographyCollection(profiles, capture.Received, capture.IndexSha256), document.CollectedAt,
                        document.Producer, document.Title, document.Url, document.License, cancellationToken);
                    var accepted = await snapshots.AcceptEcologieAnalysisAsync(snapshot with { Document = document }, claim,
                        input, attempt.Id, response, cancellationToken);
                    return new EnrichmentResult(accepted.Outcome is "accepted" or "unchanged" ? "documented" : accepted.Outcome);
                }
                catch (InvalidDataException)
                {
                    return new EnrichmentResult("preserved-current-edition");
                }
            }, token);
    }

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

    private string EditionHash(IReadOnlyList<AuthorizedNotice> notices, int received, string indexSha256) =>
        Convert.ToHexStringLower(Hash(new
        {
            Contract, EcologieBiographyReading.ReasoningEffort, project.Region, project.ProjectId, received, indexSha256,
            notices = notices.Select(item => new
            {
                item.Notice.Document.Url, item.Notice.Document.Sha256, item.Items, item.Authorization
            }).OrderBy(item => item.Url, StringComparer.Ordinal)
        }));

    private static ObservationDocument CollectionDocument(DateTimeOffset collectedAt, string sha256) =>
        new(CollectionKey, Contract, EcologieBiographyConnector.Producer, "Collection des notices vérifiées dans l’index des ministres",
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
        long revision, CancellationToken token) =>
        (await connection.QueryAsync<PriorPosition>(new CommandDefinition("""
            SELECT document.url, proof.locator, role.title, role.effective_from_raw AS StartsAt, role.effective_to_raw AS EndsAt,
                   role.position_kind AS PositionKind, organization.source_entity_id AS OrganizationKey,
                   organization.display_name AS OrganizationName, organization.original_type AS OrganizationType, organization.sector,
                   organization.acronym, organization_proof.locator AS OrganizationLocator,
                   EXISTS (SELECT FROM ingestion.public_observation_by_id(proof.id)) AS Public,
                   ARRAY(SELECT scope || ':' || external_id
                       FROM ingestion.observation_withdrawal_key
                       WHERE observation_id IN (proof.id, organization_proof.id, person.observation_id)
                       UNION SELECT 'observation:' || proof.external_id
                       UNION SELECT 'observation:' || proof.source_record_id WHERE proof.source_record_id IS NOT NULL
                       UNION SELECT 'observation:' || organization_proof.external_id
                       UNION SELECT 'observation:' || organization_proof.source_record_id
                            WHERE organization_proof.source_record_id IS NOT NULL
                       UNION SELECT 'observation:' || group_key FROM ingestion.observation_exclusion_group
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
            WHERE (batch.source, batch.revision) = (@Source, @revision)
            ORDER BY proof.id
            """, new { Source, revision }, transaction, cancellationToken: token))).ToArray();

    private sealed record Approval(int[] Items, string Reference);
    private sealed record AuthorizedNotice(EcologieBiographyConnector.Notice Notice, int[] Items, string Authorization);
    private sealed record Capture(long Basis, string Edition, int Received, string IndexSha256, AuthorizedNotice[] Notices, string[] Aliases);
    private sealed record CapturedRow(string? Input, DateTime CollectedAt, string Sha256, bool Published);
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
