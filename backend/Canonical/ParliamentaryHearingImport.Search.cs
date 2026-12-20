using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class ParliamentaryHearingImport
{
    private async Task<string> SearchAsync(string kind, CancellationToken token)
    {
        var enabled = SearchEnabled(kind);
        if (!configuration.GetValue<bool>(enabled))
            return "permission-pending";
        await using var db = await dataSource.OpenConnectionAsync(token);
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
            SELECT @kind, request_key, revision, 1 FROM knowledge.pending_parliamentary_affiliation
            ON CONFLICT (kind, request_key) DO UPDATE SET input_revision = EXCLUDED.input_revision,
                outcome = NULL, next_attempt_at = statement_timestamp(), attempts = 0
            WHERE (knowledge.enrichment_request.outcome = 'lead-unavailable' OR
                   knowledge.enrichment_request.input_revision <> EXCLUDED.input_revision)
              AND (knowledge.enrichment_request.lease_expires_at IS NULL OR
                   knowledge.enrichment_request.lease_expires_at <= statement_timestamp())
            """, new { kind }, cancellationToken: token));
        var queue = new EnrichmentQueue(dataSource);
        await queue.RecoverExpiredAsync(kind, 20, 24, """
            SELECT FROM knowledge.pending_parliamentary_affiliation lead
            WHERE (lead.request_key, lead.revision) = (r.request_key, r.input_revision)
            """, token);
        if (await queue.ClaimAsync(kind, token, archivedOnly: false) is not { } claim)
            return "unchanged";

        var source = kind == AssembleeSearch ? AssembleeSource : SenateSource;
        if (await CurrentAsync(token) is not { } lead || !configuration.GetValue<bool>(enabled))
            return await FinishAsync("lead-unavailable", null, clear: true);

        var signature = DocumentExtraction.Digest(JsonSerializer.Serialize(new[] { lead.GivenName, lead.FamilyName }));
        var initial = new SearchProgress
        {
            ThroughOn = Today.ToDateTime(TimeOnly.MinValue),
            Stage = kind == AssembleeSearch ? "assembly" : "senate-global"
        };
        if (await StartAsync() is not { } progress)
            return await FinishAsync("lead-unavailable", null, clear: true);
        initial = initial with { ThroughOn = progress.ThroughOn };
        var after = DateOnly.FromDateTime(lead.AfterOn);
        var through = DateOnly.FromDateTime(progress.ThroughOn);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var cancellation = timeout.Token;
        try
        {
            for (var index = 0; index < (kind == AssembleeSearch ? 5 : 6); index++)
            {
                if (!await StillEligibleAsync(cancellation))
                    return await FinishAsync("lead-unavailable", null, clear: true);
                var assets = new List<HearingAsset>();
                SearchProgress? next;
                if (progress.Stage == "assembly")
                {
                    var page = progress.AssemblyPage is null ? null : new Uri(progress.AssemblyPage);
                    var result = await assembly.SearchPublishedReportsAsync(lead.GivenName, lead.FamilyName,
                        after, through, page, cancellation);
                    if (!ProgressMatches(progress, result.Total, result.ResultIds))
                        return await RestartAsync();
                    if (result.Incomplete)
                        break;
                    var seen = progress.ResultIds.Concat(result.ResultIds).ToArray();
                    if (result.NextPage is null && result.Total is { } total && seen.Length != total)
                        return await RestartAsync();
                    next = result.NextPage is null ? null : progress with
                    {
                        AssemblyPage = result.NextPage.AbsoluteUri,
                        ExpectedTotal = result.Total,
                        ResultIds = seen
                    };
                    foreach (var report in result.Reports)
                    {
                        if (!await StillEligibleAsync(cancellation))
                            return await FinishAsync("lead-unavailable", null, clear: true);
                        var asset = await assembly.ReadAssetAsync(report, cancellation);
                        if (!await CaptureForSearchAsync(asset))
                            return await FinishAsync("lead-unavailable", null, clear: true);
                        assets.Add(asset);
                    }
                }
                else
                {
                    IReadOnlyList<SenateHearingSearchResult> matches;
                    if (progress.Stage == "senate-global")
                    {
                        var result = await senate.SearchAffiliationsAsync(lead.GivenName, lead.FamilyName,
                            after, through, cancellation);
                        // The overview can be a sample. The full category searches establish coverage.
                        if (result.Incomplete)
                        {
                            matches = [];
                            next = progress with { Stage = "senate-reports" };
                        }
                        else
                        {
                            matches = result.Matches;
                            next = null;
                        }
                    }
                    else
                    {
                        var category = progress.Stage == "senate-reports" ? SenateHearingSearchKind.Report : SenateHearingSearchKind.CommissionMinutes;
                        var page = await senate.ReadAffiliationCategoryPageAsync(lead.GivenName, lead.FamilyName,
                            after, through, category, progress.SenateOffset, cancellation);
                        if (!ProgressMatches(progress, page.Total, page.ResultIds))
                            return await RestartAsync();
                        if (page.Incomplete)
                            break;
                        var seen = progress.ResultIds.Concat(page.ResultIds).ToArray();
                        if (page.NextOffset is null && page.Total != seen.Length)
                            return await RestartAsync();
                        matches = page.Rows.OfType<SenateHearingSearchResult>().ToArray();
                        next = page.NextOffset is { } offset ? progress with
                        {
                            SenateOffset = offset,
                            ExpectedTotal = page.Total,
                            ResultIds = seen
                        } : category == SenateHearingSearchKind.Report ? progress with
                        {
                            Stage = "senate-minutes",
                            SenateOffset = 0,
                            ExpectedTotal = null,
                            ResultIds = []
                        } : null;
                    }
                    foreach (var match in matches.Distinct())
                    {
                        if (!await StillEligibleAsync(cancellation))
                            return await FinishAsync("lead-unavailable", null, clear: true);
                        var edition = match.Kind == SenateHearingSearchKind.Report ?
                            await senate.ReadCatalogueReportAsync(new SenateHearingReport(match.Url), cancellation) :
                            await senate.ReadCommissionMinutesAsync(match.Url, cancellation);
                        if (edition.Asset is not { } asset)
                            throw new InvalidDataException("L’édition d’audition recherchée est indisponible.");
                        if (!await CaptureForSearchAsync(asset))
                            return await FinishAsync("lead-unavailable", null, clear: true);
                        assets.Add(asset);
                    }
                }
                if (await CheckpointAsync(next, assets) is { } outcome)
                    return outcome;
            }
        }
        catch (Exception error) when (IncompleteRead(error, token))
        {
            ReportFailure(kind, "search", error);
        }
        return await FinishAsync("incomplete-search", clock.GetUtcNow().AddDays(1));

        Task<SearchLead?> CurrentAsync(CancellationToken ct, NpgsqlTransaction? tx = null) => db.QuerySingleOrDefaultAsync<SearchLead>(new CommandDefinition("""
            SELECT given_name AS "GivenName", family_name AS "FamilyName", after_on::timestamp AS "AfterOn"
            FROM knowledge.pending_parliamentary_affiliation lead
            JOIN knowledge.enrichment_request request ON (request.request_key, request.input_revision) = (lead.request_key, lead.revision)
            WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.lease_token) =
                (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @LeaseToken)
              AND request.lease_expires_at > statement_timestamp()
            """, claim, tx, cancellationToken: ct));

        async Task<bool> StillEligibleAsync(CancellationToken ct, NpgsqlTransaction? tx = null) =>
            configuration.GetValue<bool>(enabled) && lead == await CurrentAsync(ct, tx);

        async Task<bool> CaptureForSearchAsync(HearingAsset asset)
        {
            if (!await StillEligibleAsync(cancellation))
                return false;
            await CaptureAsync(source, asset, "documentary_search", cancellation);
            return true;
        }

        async Task<SearchProgress?> StartAsync()
        {
            await using var tx = await db.BeginTransactionAsync(token);
            if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token) || !await StillEligibleAsync(token, tx))
                return null;
            var saved = await db.QuerySingleOrDefaultAsync<SearchProgress>(new CommandDefinition("""
                SELECT through_on::timestamp AS "ThroughOn", stage AS "Stage", assembly_page AS "AssemblyPage",
                    senate_offset AS "SenateOffset", expected_total AS "ExpectedTotal", result_ids AS "ResultIds",
                    mention_document_ids AS "MentionDocumentIds"
                FROM knowledge.parliamentary_hearing_search_progress
                WHERE (kind, request_key, input_revision, documentary_generation, lead_signature, after_on) =
                    (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @signature, @AfterOn::date)
                """, new { claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration, signature, lead.AfterOn }, tx, cancellationToken: token));
            if (saved is null)
                await SaveAsync(initial, tx, token);
            if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token) || !await StillEligibleAsync(token, tx))
                return null;
            await tx.CommitAsync(token);
            return saved ?? initial;
        }

        Task SaveAsync(SearchProgress state, NpgsqlTransaction tx, CancellationToken ct) => db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.parliamentary_hearing_search_progress (kind, request_key, input_revision, documentary_generation,
                lead_signature, after_on, through_on, stage, assembly_page, senate_offset, expected_total, result_ids, mention_document_ids)
            VALUES (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @signature, @AfterOn::date, @ThroughOn::date,
                @Stage, @AssemblyPage, @SenateOffset, @ExpectedTotal, @ResultIds, @MentionDocumentIds)
            ON CONFLICT (kind, request_key) DO UPDATE SET input_revision = EXCLUDED.input_revision,
                documentary_generation = EXCLUDED.documentary_generation, lead_signature = EXCLUDED.lead_signature,
                after_on = EXCLUDED.after_on, through_on = EXCLUDED.through_on, stage = EXCLUDED.stage,
                assembly_page = EXCLUDED.assembly_page, senate_offset = EXCLUDED.senate_offset,
                expected_total = EXCLUDED.expected_total, result_ids = EXCLUDED.result_ids,
                mention_document_ids = EXCLUDED.mention_document_ids
            """, new
        {
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            signature,
            lead.AfterOn,
            state.ThroughOn,
            state.Stage,
            state.AssemblyPage,
            state.SenateOffset,
            state.ExpectedTotal,
            state.ResultIds,
            state.MentionDocumentIds
        }, tx, cancellationToken: ct));

        async Task<string?> CheckpointAsync(SearchProgress? next, IReadOnlyList<HearingAsset> assets)
        {
            await using var tx = await db.BeginTransactionAsync(cancellation);
            await SnapshotStore.LockSourceAsync(db, tx, source, cancellation);
            if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, cancellation))
                return "superseded";
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);

            var mentions = progress.MentionDocumentIds.ToHashSet();
            foreach (var asset in assets)
            {
                var current = await CurrentCaptureAsync(db, tx, source, asset, cancellation);
                if (current.Withdrawn)
                    continue;
                // A false CaptureAsync result can also be an unchanged edition. If the
                // edition read here is no longer current, the page has not been verified.
                if (current.DocumentId is not { } id)
                    return await FinishInTransactionAsync("incomplete-search", clock.GetUtcNow().AddDays(1), tx);
                if (MentionsApplicant(asset, lead.GivenName, lead.FamilyName))
                    mentions.Add(id);
            }
            if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, cancellation))
                return "superseded";
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);
            if (next is not null)
            {
                var updated = next with { MentionDocumentIds = [.. mentions] };
                await SaveAsync(updated, tx, cancellation);
                if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, cancellation))
                    return "superseded";
                await tx.CommitAsync(cancellation);
                progress = updated;
                return null;
            }
            var candidates = await db.QueryAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT FROM ingestion.hearing_report_capture c
                    WHERE c.source = d.source AND c.document_id = d.id)
                FROM ingestion.document d WHERE d.source = @source AND d.id = ANY(@ids)
                    AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                    AND NOT EXISTS (SELECT FROM ingestion.withdrawal w WHERE w.source = d.source
                        AND w.scope = 'observation' AND w.external_id = d.external_id)
                """, new { source, ids = mentions.ToArray() }, tx, cancellationToken: cancellation));
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);
            // A replacement may add or remove a name; reread the affected cycle.
            if (candidates.Any(current => !current))
            {
                await SaveAsync(initial, tx, cancellation);
                return await FinishInTransactionAsync("incomplete-search", clock.GetUtcNow().AddDays(1), tx);
            }
            var discovered = candidates.Any();
            return await FinishInTransactionAsync(discovered ? "documentary-lead" : "no-documentary-claim",
                clock.GetUtcNow().AddDays(discovered ? 30 : 90), tx, clear: true);
        }

        async Task<string> RestartAsync()
        {
            await using var tx = await db.BeginTransactionAsync(cancellation);
            if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, cancellation))
                return "superseded";
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);
            await SaveAsync(initial, tx, cancellation);
            return await FinishInTransactionAsync("incomplete-search", clock.GetUtcNow().AddDays(1), tx);
        }

        async Task<string> FinishAsync(string result, DateTimeOffset? next, bool clear = false)
        {
            await using var tx = await db.BeginTransactionAsync(token);
            return await FinishInTransactionAsync(result, next, tx, clear);
        }

        async Task<string> FinishInTransactionAsync(string result, DateTimeOffset? next, NpgsqlTransaction tx, bool clear = false)
        {
            if (!await EnrichmentQueue.FinishAsync(db, tx, claim, result, next, false, token))
                return "superseded";
            if (clear)
                await db.ExecuteAsync(new CommandDefinition("""
                    DELETE FROM knowledge.parliamentary_hearing_search_progress
                    WHERE (kind, request_key) = (@Kind, @RequestKey)
                    """, claim, tx, cancellationToken: token));
            await tx.CommitAsync(token);
            return result;
        }
    }

    private static bool ProgressMatches(SearchProgress progress, int? total, IReadOnlyList<string> ids) =>
        (progress.ExpectedTotal is null || total is null || progress.ExpectedTotal == total) &&
        !ids.Intersect(progress.ResultIds, StringComparer.Ordinal).Any();

    internal static bool MentionsApplicant(HearingAsset asset, string givenName, string familyName)
    {
        static string Literal(string value) => string.Join(' ', value.Normalize(NormalizationForm.FormC)
            .ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(givenName) || string.IsNullOrWhiteSpace(familyName))
            return false;
        var name = Literal($"{givenName} {familyName}");
        return asset.Passages.Any(passage => DocumentNormalization.ContainsLiteral(Literal(passage.Text), name));
    }

    private static string CatalogueVersion(HearingAsset asset) =>
        "hearing-catalogue:" + DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            asset.Document.Version,
            asset.Document.PublishedOn,
            asset.Document.ProviderUpdatedAt,
            asset.Document.Title,
            asset.Document.Producer,
            asset.Document.License,
            asset.DepositedOn
        }));

    private static Task<SearchCapture> CurrentCaptureAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source,
        HearingAsset asset, CancellationToken token) => db.QuerySingleAsync<SearchCapture>(new CommandDefinition("""
        SELECT (SELECT c.document_id FROM ingestion.hearing_report_capture c
            JOIN ingestion.document d ON d.id = c.document_id
            WHERE c.source = @source AND c.report_key = @scope
              AND (d.external_id, d.version, d.sha256) = (@scope, @version, @Sha256)) AS "DocumentId",
            EXISTS (SELECT FROM ingestion.withdrawal w WHERE w.source = @source AND
                ((w.scope = 'document' AND w.external_id = ANY(@aliases)) OR
                 (w.scope = 'observation' AND w.external_id = @scope))) OR
            EXISTS (SELECT FROM ingestion.hearing_report_capture c
                JOIN ingestion.document d ON d.id = c.document_id
                JOIN ingestion.withdrawn_document w ON w.id = d.id
                WHERE c.source = @source AND c.report_key = @scope
                  AND (d.external_id, d.version, d.sha256) = (@scope, @version, @Sha256)) AS "Withdrawn"
        """, new
        {
            source,
            scope = asset.Scope,
            version = CatalogueVersion(asset),
            asset.Document.Sha256,
            aliases = new[] { asset.Scope, asset.Cover, asset.Document.Url, asset.Document.Sha256 }
        }, tx, cancellationToken: token));

    private sealed record SearchProgress
    {
        public required DateTime ThroughOn { get; init; }
        public required string Stage { get; init; }
        public string? AssemblyPage { get; init; }
        public int SenateOffset { get; init; }
        public int? ExpectedTotal { get; init; }
        public string[] ResultIds { get; init; } = [];
        public long[] MentionDocumentIds { get; init; } = [];

        public override string ToString() => nameof(SearchProgress);
    }

    private sealed record SearchCapture(long? DocumentId, bool Withdrawn);

    private sealed record SearchLead(string GivenName, string FamilyName, DateTime AfterOn)
    {
        public override string ToString() => nameof(SearchLead);
    }
}
