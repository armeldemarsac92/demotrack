using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ParliamentaryHearingSearchRepository(NpgsqlConnection db, EnrichmentClaim claim)
{
    internal static async Task<ParliamentaryHearingSearchRepository?> ClaimAsync(NpgsqlConnection db,
        NpgsqlDataSource dataSource, string kind, CancellationToken token)
    {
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
            return null;
        return new(db, claim);
    }

    internal Task<HearingSearchLead?> CurrentAsync(CancellationToken token, NpgsqlTransaction? tx = null) =>
        db.QuerySingleOrDefaultAsync<HearingSearchLead>(new CommandDefinition("""
            SELECT given_name AS "GivenName", family_name AS "FamilyName", after_on::timestamp AS "AfterOn"
            FROM knowledge.pending_parliamentary_affiliation lead
            JOIN knowledge.enrichment_request request ON (request.request_key, request.input_revision) = (lead.request_key, lead.revision)
            WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.lease_token) =
                (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @LeaseToken)
              AND request.lease_expires_at > statement_timestamp()
            """, claim, tx, cancellationToken: token));

    internal Task<bool> LockCurrentAsync(NpgsqlTransaction tx, CancellationToken token) =>
        EnrichmentQueue.LockCurrentAsync(db, tx, claim, token);

    internal Task LockSourceAsync(NpgsqlTransaction tx, string source, CancellationToken token) =>
        SnapshotStore.LockSourceAsync(db, tx, source, token);

    internal Task<HearingSearchProgress?> LoadAsync(string signature, DateTime afterOn, NpgsqlTransaction tx, CancellationToken token) =>
        db.QuerySingleOrDefaultAsync<HearingSearchProgress>(new CommandDefinition("""
            SELECT through_on::timestamp AS "ThroughOn", stage AS "Stage", page_token AS "Page",
                result_offset AS "Offset", expected_total AS "ExpectedTotal", result_ids AS "ResultIds",
                mention_document_ids AS "MentionDocumentIds"
            FROM knowledge.parliamentary_hearing_search_progress
            WHERE (kind, request_key, input_revision, documentary_generation, lead_signature, after_on) =
                (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @signature, @AfterOn::date)
            """, new { claim.Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration, signature, AfterOn = afterOn }, tx, cancellationToken: token));

    internal Task SaveAsync(HearingSearchProgress state, string signature, DateTime afterOn, NpgsqlTransaction tx, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.parliamentary_hearing_search_progress (kind, request_key, input_revision, documentary_generation,
                lead_signature, after_on, through_on, stage, page_token, result_offset, expected_total, result_ids, mention_document_ids)
            VALUES (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @signature, @AfterOn::date, @ThroughOn::date,
                @Stage, @Page, @Offset, @ExpectedTotal, @ResultIds, @MentionDocumentIds)
            ON CONFLICT (kind, request_key) DO UPDATE SET input_revision = EXCLUDED.input_revision,
                documentary_generation = EXCLUDED.documentary_generation, lead_signature = EXCLUDED.lead_signature,
                after_on = EXCLUDED.after_on, through_on = EXCLUDED.through_on, stage = EXCLUDED.stage,
                page_token = EXCLUDED.page_token, result_offset = EXCLUDED.result_offset,
                expected_total = EXCLUDED.expected_total, result_ids = EXCLUDED.result_ids,
                mention_document_ids = EXCLUDED.mention_document_ids
            """, new
        {
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            signature,
            AfterOn = afterOn,
            state.ThroughOn,
            state.Stage,
            state.Page,
            state.Offset,
            state.ExpectedTotal,
            state.ResultIds,
            state.MentionDocumentIds
        }, tx, cancellationToken: token));

    internal Task<IEnumerable<bool>> CurrentCandidatesAsync(NpgsqlTransaction tx, string source, long[] ids, CancellationToken token) =>
        db.QueryAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM ingestion.hearing_report_capture c
                WHERE c.source = d.source AND c.document_id = d.id)
            FROM ingestion.document d WHERE d.source = @source AND d.id = ANY(@ids)
                AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                AND NOT EXISTS (SELECT FROM ingestion.withdrawal w WHERE w.source = d.source
                    AND w.scope = 'observation' AND w.external_id = d.external_id)
            """, new { source, ids }, tx, cancellationToken: token));

    internal Task<HearingSearchCapture> CurrentCaptureAsync(NpgsqlTransaction tx, string source,
        HearingAsset asset, string version, CancellationToken token) => db.QuerySingleAsync<HearingSearchCapture>(new CommandDefinition("""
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
            version,
            asset.Document.Sha256,
            aliases = new[] { asset.Scope, asset.Cover, asset.Document.Url, asset.Document.Sha256 }
        }, tx, cancellationToken: token));

    internal async Task<bool> FinishAsync(NpgsqlTransaction tx, string result, DateTimeOffset? next, bool clear,
        CancellationToken token)
    {
        if (!await EnrichmentQueue.FinishAsync(db, tx, claim, result, next, false, token))
            return false;
        if (clear)
            await db.ExecuteAsync(new CommandDefinition("""
                DELETE FROM knowledge.parliamentary_hearing_search_progress
                WHERE (kind, request_key) = (@Kind, @RequestKey)
                """, claim, tx, cancellationToken: token));
        await tx.CommitAsync(token);
        return true;
    }
}

internal sealed record HearingSearchProgress
{
    public required DateTime ThroughOn { get; init; }
    public required string Stage { get; init; }
    public string? Page { get; init; }
    public int Offset { get; init; }
    public int? ExpectedTotal { get; init; }
    public string[] ResultIds { get; init; } = [];
    public long[] MentionDocumentIds { get; init; } = [];

    public override string ToString() => nameof(HearingSearchProgress);
}

internal sealed record HearingSearchCapture(long? DocumentId, bool Withdrawn);

internal sealed record HearingSearchLead(string GivenName, string FamilyName, DateTime AfterOn)
{
    public override string ToString() => nameof(HearingSearchLead);
}
