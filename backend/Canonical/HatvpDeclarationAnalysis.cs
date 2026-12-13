using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HatvpDeclarationAnalysis(HatvpConnector connector, IConfiguration configuration,
    MobilityResponsesClient responses, DocumentResponsesRun reading, DocumentAnalysisStore analyses, SnapshotStore snapshots,
    NpgsqlDataSource dataSource) : IEnrichmentProvider
{
    internal const string Source = HatvpConnector.Source;
    internal const string RequestKey = Source + ":declarations:reading";
    internal const string Contract = "hatvp-declaration-roles-v1";
    internal const string Authorizations = "Canonical:HatvpDeclarationReading:Authorizations";
    private const string CaptureChanged = "hatvp-capture-changed";

    public string Kind => Source;

    internal async Task<SnapshotResult> CollectAsync(CollectionLease? lease, CancellationToken token)
    {
        var export = await connector.ReadAsync(token);
        var structured = HatvpObservations.BuildSnapshot(export, token);
        var destination = responses.CaptureDestination();
        var approval = FindApproval(export.Document.Sha256);
        var selected = approval is null ? null : SelectRows(export, approval.Rows);
        var request = selected is not null && destination.IsConfigured ? Prepare(selected, destination) : null;
        var outcome = await CaptureAsync(structured, approval, selected, request, destination, lease, token);
        return outcome ?? await snapshots.AcceptAsync(structured, token, lease);
    }

    private async Task<SnapshotResult?> CaptureAsync(ObservationSnapshot structured, TransferApproval? approval,
        SelectedRow[]? selected, OpenAiRequest? request, ResponsesDestination destination, CollectionLease? lease,
        CancellationToken token)
    {
        var export = structured.Document;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES (@Source) ON CONFLICT DO NOTHING
            """, new { Source }, transaction, cancellationToken: token));
        if (await BiographyAnalysisCollections.RecordCaptureAsync(connection, transaction, Source,
                export.CollectedAt.ToUniversalTime(), token) is not { } revision)
            return new SnapshotResult(null, 0, "superseded", 0);

        if (approval is null)
            return await FinishAsync(null);
        if (!destination.IsConfigured || selected is null)
            return await FinishAsync("transfer-pending");
        if (request is null)
            return await FinishAsync("input-too-large");

        var edition = EditionFingerprint(export.Sha256, approval, request, destination);
        var version = HatvpObservations.ApprovedDocumentVersionPrefix + edition;
        var locators = approval.Rows.Select(row => row.Locator).ToArray();
        var organizations = approval.Rows.Select(row => row.IncludeOrganization).ToArray();
        var published = await connection.QuerySingleOrDefaultAsync<PublishedReading>(new CommandDefinition("""
            SELECT batch.id, published.version, EXISTS (
                SELECT FROM knowledge.document_analysis_binding AS binding
                JOIN ingestion.document AS captured ON (captured.source, captured.id) = (binding.kind, binding.input_document_id)
                WHERE binding.admitted_batch_id = batch.id AND binding.kind = @Source AND binding.withdrawn_at IS NULL
                  AND (captured.analysis_input -> 'Locators') <@ to_jsonb(@locators::text[])
                  AND jsonb_typeof(captured.analysis_input -> 'Rows') = 'array'
                  AND NOT EXISTS (
                      SELECT FROM jsonb_path_query(captured.analysis_input, '$.Rows[*]') AS prior(row)
                      WHERE prior.row ->> 'IncludeOrganization' = 'true'
                        AND NOT EXISTS (
                            SELECT FROM unnest(@locators::text[], @organizations::boolean[]) AS approved(locator, include_organization)
                            WHERE approved.locator = prior.row ->> 'Locator' AND approved.include_organization
                        )
                  )
            ) AS CoversPrior
            FROM ingestion.batch AS batch
            JOIN ingestion.document AS published ON published.id = batch.document_id
            WHERE (batch.source, batch.revision, published.sha256) = (@Source, @revision, @Sha256)
              AND starts_with(published.version, @ApprovedDocumentVersionPrefix)
            """, new { Source, revision, export.Sha256, HatvpObservations.ApprovedDocumentVersionPrefix, locators, organizations },
            transaction, cancellationToken: token));
        if (published?.Version == version)
            return await FinishAsync("unchanged", published.Id);
        if (published is { CoversPrior: false })
            return await FinishAsync("preserved-current-edition");

        // The structured snapshot deduplicates positions by ID. Map each approved row in isolation so a
        // withdrawal of that shared ID applies even when the approved locator was the duplicate.
        var legacyRoles = selected.Select(row => HatvpDeclarationMapping.Map(row.Declaration with { Activities = [row.Activity] })
            .Positions.SingleOrDefault(role => role.Locator == row.Input.Locator)).ToArray();
        var groups = legacyRoles.OfType<DeclaredPosition>().Where(role => role.MandateGroupId is not null)
            .Select(role => new GroupMember(role.MandateGroupId!, role.MandateGroupMember ?? role.Id)).Distinct().ToArray();
        var aliases = await ReadAliasesAsync(connection, transaction, structured, selected, legacyRoles, locators, token);
        var capture = new Capture(revision, export.Sha256, approval.Reference, destination.Region!, destination.Project!,
            approval.Rows, locators, aliases, edition, groups);
        var payload = JsonSerializer.SerializeToUtf8Bytes(capture);
        var fingerprint = SHA256.HashData(payload);
        var sha = Convert.ToHexStringLower(fingerprint);
        if (await IsWithdrawnAsync(connection, transaction, groups, aliases, sha, token))
            return await FinishAsync("withdrawn");

        var document = export with { ExternalId = RequestKey, Version = Contract, Sha256 = sha };
        var queued = await DocumentAnalysisStore.QueueCapturedDocumentAsync(connection, transaction, Source, document,
            fingerprint, null, token, analysisInput: Encoding.UTF8.GetString(payload));
        return await FinishAsync(queued.Outcome, keepRequest: queued.Outcome is "analysis-queued" or "unchanged");

        async Task<SnapshotResult?> FinishAsync(string? outcome, Guid? batchId = null, bool keepRequest = false)
        {
            await BiographyAnalysisCollections.InvalidateOlderRequestsAsync(connection, transaction, Source, CaptureChanged,
                export.CollectedAt.ToUniversalTime(), keepRequest ? [RequestKey] : [], batchId, token);
            if (lease is not null)
                await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
            await transaction.CommitAsync(token);
            return outcome is null ? null : new SnapshotResult(batchId, revision, outcome, 0);
        }
    }

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        if (claim.RequestKey != RequestKey)
            return new EnrichmentResult("superseded");
        var captured = await analyses.ReadCapturedInputAsync(claim, token);
        if (captured is null)
            return new EnrichmentResult("superseded");
        if (captured.Payload is null)
            return new EnrichmentResult("withdrawn");
        var capture = JsonSerializer.Deserialize<Capture>(captured.Payload)
            ?? throw new InvalidDataException("La capture de lecture HATVP est absente.");

        var destination = responses.CaptureDestination();
        if (!IsAuthorized(capture, destination))
            return TransferPending();
        var export = await connector.ReadAsync(token);
        if (export.Document.Sha256 != capture.ExportSha256)
            return new EnrichmentResult("superseded");
        var selected = SelectRows(export, capture.Rows);
        if (selected is null || !capture.Locators.SequenceEqual(capture.Rows.Select(row => row.Locator), StringComparer.Ordinal))
            return new EnrichmentResult("superseded");
        var request = Prepare(selected, destination);
        if (request is null)
            return new EnrichmentResult("input-too-large");
        var approval = new TransferApproval(capture.TransferReference, capture.Rows);
        var edition = EditionFingerprint(capture.ExportSha256, approval, request, destination);
        if (edition != capture.EditionFingerprint)
            return new EnrichmentResult("superseded");

        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(capture));
        var input = new DocumentAnalysisInput(edition, MobilityResponsesClient.Model, Contract,
            HatvpDeclarationReading.PromptVersion, HatvpDeclarationReading.SchemaVersion, null, default,
            export.Document.Url, Convert.ToHexStringLower(fingerprint), Contract,
            MaySubmit: !string.IsNullOrWhiteSpace(destination.Key), InputDocumentId: claim.InputRevision,
            DocumentAliases: capture.Aliases, DocumentaryInput: fingerprint, ExpectedSourceRevision: capture.Basis,
            SourceEditionSha256: capture.ExportSha256);

        return await reading.ReadAsync(claim, input, (_, _, _) => Task.FromResult<OpenAiRequest?>(request),
            async (attempt, response, cancellationToken) =>
            {
                if (!IsAuthorized(capture, responses.CaptureDestination()))
                    return TransferPending();

                IReadOnlyDictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>> roles;
                try
                {
                    roles = HatvpDeclarationReading.Read(response, selected.Select(row => row.Input).ToArray());
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    return new EnrichmentResult("analysis-invalid-response");
                }

                var snapshot = HatvpObservations.BuildSnapshot(export, cancellationToken, roles, edition, capture.ExportSha256);
                var accepted = await snapshots.AcceptHatvpDeclarationAnalysisAsync(snapshot, claim, input, attempt.Id,
                    response, cancellationToken);
                return new EnrichmentResult(accepted.Outcome is "accepted" or "unchanged" ? "documented" : accepted.Outcome);
            }, token, destination,
            stillAuthorized: () => responses.CaptureDestination() == destination && IsAuthorized(capture, destination));
    }

    private OpenAiRequest? Prepare(SelectedRow[] selected, ResponsesDestination destination) =>
        HatvpDeclarationReading.Prepare(responses, selected.Select(row => row.Input).ToArray(), destination);

    private bool IsAuthorized(Capture capture, ResponsesDestination destination) =>
        destination.IsConfigured && (capture.Region, capture.Project) == (destination.Region, destination.Project)
        && FindApproval(capture.ExportSha256) is { } current && current.Reference == capture.TransferReference
        && current.Rows.SequenceEqual(capture.Rows);

    private TransferApproval? FindApproval(string sha)
    {
        var approvals = configuration.GetSection(Authorizations).GetChildren()
            .Where(item => item["Sha256"] == sha).Take(2).ToArray();
        if (approvals.Length != 1 || string.IsNullOrWhiteSpace(approvals[0]["Reference"]))
            return null;

        var rows = new SortedDictionary<string, ApprovedRow>(StringComparer.Ordinal);
        foreach (var item in approvals[0].GetSection("Rows").GetChildren())
        {
            var locator = item["Locator"];
            var organization = item["IncludeOrganization"];
            if (string.IsNullOrWhiteSpace(locator) ||
                !bool.TryParse(organization ?? "false", out var includeOrganization) ||
                !bool.TryParse(item["AllowEmpty"] ?? "false", out var allowEmpty) ||
                !rows.TryAdd(locator, new ApprovedRow(locator, includeOrganization, allowEmpty)))
                return null;
        }
        return rows.Count == 0 ? null : new TransferApproval(approvals[0]["Reference"]!, rows.Values.ToArray());
    }

    private static SelectedRow[]? SelectRows(HatvpSnapshot export, ApprovedRow[] approved)
    {
        var locators = approved.Select(item => item.Locator).ToHashSet(StringComparer.Ordinal);
        var activities = export.Declarations.SelectMany(declaration => declaration.Activities
            .Where(activity => locators.Contains(activity.Locator)).Select(activity => (Declaration: declaration, Activity: activity)))
            .ToDictionary(item => item.Activity.Locator, StringComparer.Ordinal);
        var selected = new List<SelectedRow>(approved.Length);
        foreach (var row in approved)
        {
            if (!activities.TryGetValue(row.Locator, out var item) || item.Activity.Title is not { } title)
                return null;

            var organization = row.IncludeOrganization ? item.Activity.Organization : null;
            var id = FormattableString.Invariant($"r{selected.Count + 1}");
            selected.Add(new SelectedRow(item.Declaration, item.Activity, new HatvpDeclarationReading.Row(id,
                item.Activity.Kind, title, organization, row.Locator, row.AllowEmpty)));
        }
        return selected.ToArray();
    }

    private static async Task<string[]> ReadAliasesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot structured, SelectedRow[] selected, DeclaredPosition?[] legacyRoles, string[] locators,
        CancellationToken token)
    {
        var export = structured.Document;
        var aliases = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT 'document:' || key
            FROM unnest(ingestion.document_withdrawal_keys(@Source, @ExternalId, @Version, @Sha256)) AS keys(key)
            UNION
            SELECT 'observation:' || alias.key
            FROM ingestion.document AS edition
            JOIN ingestion.batch AS batch ON (batch.source, batch.document_id) = (edition.source, edition.id)
            JOIN ingestion.observation AS role ON role.batch_id = batch.id
            JOIN ingestion.position_observation AS detail ON (detail.batch_id, detail.observation_id) = (role.batch_id, role.id)
            CROSS JOIN LATERAL (VALUES (role.external_id), (detail.organization_key)) AS alias(key)
            WHERE (edition.source, edition.external_id, edition.sha256) = (@Source, @ExternalId, @Sha256)
              AND role.locator = ANY(@locators) AND alias.key IS NOT NULL
            """, new { Source, export.ExternalId, export.Version, export.Sha256, locators }, transaction,
            cancellationToken: token))).ToHashSet(StringComparer.Ordinal);

        var declarations = selected.Select(row => row.Declaration.Locator).ToHashSet(StringComparer.Ordinal);
        foreach (var declaration in structured.Observations.OfType<DeclarationObservation>()
                     .Where(item => declarations.Contains(item.Evidence.Locator)))
        {
            aliases.Add("observation:" + declaration.Evidence.ExternalId);
            foreach (var alias in declaration.Evidence.WithdrawalKeys ?? [])
                aliases.Add(alias.Scope + ":" + alias.Key);
        }
        foreach (var (row, role) in selected.Zip(legacyRoles))
        {
            if (role is null)
                continue;
            aliases.Add("observation:" + role.Id);
            foreach (var alias in role.WithdrawalAliases)
                aliases.Add("observation:" + alias);
            if (row.Input.Organization is not null && role.OrganizationId is { } organizationId)
                aliases.Add("observation:" + organizationId);
        }
        return aliases.Order(StringComparer.Ordinal).ToArray();
    }

    private static Task<bool> IsWithdrawnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        GroupMember[] groups, string[] aliases, string sha, CancellationToken token)
    {
        return connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT knowledge.document_analysis_withdrawn(@Source, NULL, @RequestKey, @Contract, @sha, NULL, @aliases)
                OR EXISTS (
                    SELECT FROM ingestion.withdrawal AS withdrawal
                    WHERE withdrawal.source = @Source
                      AND (withdrawal.scope || ':' || withdrawal.external_id) = ANY(@aliases)
                ) OR EXISTS (
                    SELECT FROM unnest(@groups::text[], @members::text[]) AS selected(group_key, member_key)
                    JOIN ingestion.withdrawal_group AS guard ON (guard.source, guard.group_key) = (@Source, selected.group_key)
                    WHERE NOT (selected.member_key = ANY(guard.retained_keys))
                )
            """, new { Source, RequestKey, Contract, sha, aliases,
                groups = groups.Select(group => group.GroupKey).ToArray(),
                members = groups.Select(group => group.MemberKey).ToArray()
            }, transaction, cancellationToken: token));
    }

    private static string EditionFingerprint(string sha, TransferApproval approval, OpenAiRequest request,
        ResponsesDestination destination) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Source, Contract, HatvpDeclarationReading.PromptVersion, HatvpDeclarationReading.SchemaVersion,
            ExportSha256 = sha, approval.Reference, approval.Rows, destination.Region, destination.Project,
            RequestSha256 = request.ComputeSha256()
        })));

    private static EnrichmentResult TransferPending() => new("transfer-pending", TimeSpan.FromDays(1));

    private sealed record ApprovedRow(string Locator, bool IncludeOrganization,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowEmpty = false);
    private sealed record GroupMember(string GroupKey, string MemberKey);
    private sealed record PublishedReading(Guid Id, string Version, bool CoversPrior);
    private sealed record TransferApproval(string Reference, ApprovedRow[] Rows);
    private sealed record SelectedRow(HatvpDeclaration Declaration, HatvpActivity Activity, HatvpDeclarationReading.Row Input);
    private sealed record Capture(long Basis, string ExportSha256, string TransferReference, string Region, string Project,
        ApprovedRow[] Rows, string[] Locators, string[] Aliases, string EditionFingerprint,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupMember[]? Groups = null);
}
