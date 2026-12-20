using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class ProfessionalAffiliationSearchRepository(NpgsqlConnection db, EnrichmentClaim claim, bool requiresWebsite)
{
    // Include every live proof and the exact search parameters. A surviving request key alone is insufficient.
    private const string Fingerprint = "sha256(convert_to(jsonb_agg(DISTINCT to_jsonb(lead) ORDER BY to_jsonb(lead))::text,'UTF8'))";

    internal sealed record Current(ProfessionalAffiliationSearch.Lead[] Leads, bool Documented)
    {
        internal ProfessionalAffiliationSearch.Lead? Lead => Leads is [var lead] ? lead : null;
    }

    private sealed record CurrentLead(string RequestKey, string Siren, string EmployerName, string? UsageName,
        string? WebsiteOrigin, string GivenName, string FamilyName, DateTime AfterOn, bool Documented)
    {
        internal ProfessionalAffiliationSearch.Lead ToLead() => new(RequestKey, Siren, EmployerName, UsageName,
            WebsiteOrigin, GivenName, FamilyName, AfterOn);
    }

    internal static Task RefreshAsync(NpgsqlConnection db, string source, bool requiresWebsite, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition($"""
            WITH eligible AS MATERIALIZED (
                SELECT * FROM knowledge.professional_publication_lead WHERE NOT @requiresWebsite OR website_origin IS NOT NULL
            ), inputs AS MATERIALIZED (
                SELECT request_key, max(document_id) AS document_id, {Fingerprint} AS fingerprint
                FROM eligible lead GROUP BY request_key
            ), stock AS MATERIALIZED (
                SELECT request_key FROM knowledge.professional_publication_stock
            ), live AS MATERIALIZED (
                SELECT inputs.*, stock.request_key IS NOT NULL AS documented
                FROM inputs LEFT JOIN stock USING (request_key)
            ), queued AS (
                INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision,
                    documentary_input, priority, outcome, next_attempt_at)
                SELECT @source, request_key, document_id, fingerprint, 1,
                    CASE WHEN documented THEN 'documented' END, CASE WHEN NOT documented THEN statement_timestamp() END
                FROM live ORDER BY request_key
                ON CONFLICT (kind, request_key) DO UPDATE SET documentary_input = EXCLUDED.documentary_input,
                    input_revision = EXCLUDED.input_revision, documentary_generation = existing.documentary_generation + CASE
                        WHEN (existing.input_revision, existing.documentary_input) IS DISTINCT FROM
                             (EXCLUDED.input_revision, EXCLUDED.documentary_input) THEN 1 ELSE 0 END,
                    outcome = EXCLUDED.outcome, attempts = 0, next_attempt_at = EXCLUDED.next_attempt_at,
                    lease_token = NULL, lease_expires_at = NULL
                WHERE (existing.lease_expires_at IS NULL OR existing.lease_expires_at <= statement_timestamp())
                  AND ((existing.input_revision, existing.documentary_input) IS DISTINCT FROM
                       (EXCLUDED.input_revision, EXCLUDED.documentary_input)
                       OR existing.outcome = 'lead-unavailable'
                       OR (existing.outcome IS NOT DISTINCT FROM 'documented') IS DISTINCT FROM
                          (EXCLUDED.outcome IS NOT DISTINCT FROM 'documented'))
            )
            UPDATE knowledge.enrichment_request q SET outcome = 'lead-unavailable', next_attempt_at = NULL, attempts = 0,
                lease_token = NULL, lease_expires_at = NULL, documentary_generation = q.documentary_generation + 1
            WHERE q.kind = @source AND (q.lease_expires_at IS NULL OR q.lease_expires_at <= statement_timestamp())
              AND q.outcome IS DISTINCT FROM 'lead-unavailable'
              AND NOT EXISTS (SELECT FROM live WHERE request_key = q.request_key)
            """, new { source, requiresWebsite }, cancellationToken: token));

    internal static async Task<ProfessionalAffiliationSearchRepository?> ClaimAsync(NpgsqlConnection db,
        NpgsqlDataSource dataSource, string source, bool requiresWebsite, CancellationToken token)
    {
        var queue = new EnrichmentQueue(dataSource);
        await queue.RecoverExpiredAsync(source, 100, 1, """
            SELECT FROM knowledge.professional_publication_lead lead WHERE lead.request_key = r.request_key
            """, token);
        var claim = await queue.ClaimAsync(source, token, archivedOnly: false);
        return claim is null ? null : new(db, claim, requiresWebsite);
    }

    internal async Task<Current?> CurrentAsync(CancellationToken token)
    {
        await using var tx = await db.BeginTransactionAsync(token);
        if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token))
            return null;
        var current = await ReadCurrentAsync(tx, token);
        await tx.CommitAsync(token);
        return current;
    }

    internal sealed record Examined(string Reference, string CatalogueVersion, string Outcome, DateTime CheckedAt);

    internal async Task<Dictionary<string, Examined>> ProgressAsync(CancellationToken token)
    {
        var rows = await db.QueryAsync<Examined>(new CommandDefinition("""
            SELECT p.reference AS "Reference", p.catalogue_version AS "CatalogueVersion",
                CASE WHEN EXISTS (SELECT FROM ingestion.withdrawal w
                        WHERE w.source = p.kind AND w.scope = 'document'
                          AND w.external_id IN (p.reference, p.document_ref, p.document_sha256))
                    OR EXISTS (SELECT FROM ingestion.document d JOIN ingestion.withdrawn_document w USING (id)
                        WHERE (d.source, d.external_id, d.sha256, d.url) =
                              (p.kind, p.document_ref, p.document_sha256, p.reference))
                    THEN 'withdrawn' ELSE p.outcome END AS "Outcome", p.checked_at AS "CheckedAt"
            FROM knowledge.professional_search_progress p
            WHERE (p.kind, p.request_key, p.input_revision, p.documentary_generation) =
                  (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration)
            """, claim, cancellationToken: token));
        return rows.ToDictionary(row => row.Reference, StringComparer.Ordinal);
    }

    internal async Task<bool> RecordAsync(ProfessionalAffiliationSearch.Lead lead, ProfessionalAffiliationSearch.Candidate candidate,
        SourceDocument? document, string outcome, CancellationToken token)
    {
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, claim.Kind, token);
        if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token) ||
            (await ReadCurrentAsync(tx, token)).Lead != lead)
            return false;
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO knowledge.professional_search_progress (kind, request_key, input_revision, documentary_generation,
                reference, catalogue_version, document_ref, document_sha256, outcome)
            VALUES (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration,
                @Reference, @CatalogueVersion, @DocumentRef, @DocumentSha256, @outcome)
            ON CONFLICT (kind, request_key, reference) DO UPDATE SET
                input_revision = EXCLUDED.input_revision, documentary_generation = EXCLUDED.documentary_generation,
                catalogue_version = EXCLUDED.catalogue_version, document_ref = EXCLUDED.document_ref,
                document_sha256 = EXCLUDED.document_sha256, outcome = EXCLUDED.outcome, checked_at = statement_timestamp()
            """, new
        {
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            candidate.Reference,
            candidate.CatalogueVersion,
            DocumentRef = document?.ExternalId,
            DocumentSha256 = document?.Sha256,
            outcome
        }, tx, cancellationToken: token));
        await tx.CommitAsync(token);
        return true;
    }

    private async Task<Current> ReadCurrentAsync(NpgsqlTransaction tx, CancellationToken token)
    {
        var leads = (await db.QueryAsync<CurrentLead>(new CommandDefinition($"""
            WITH eligible AS MATERIALIZED (
                SELECT * FROM knowledge.professional_publication_lead
                WHERE request_key = @RequestKey AND (NOT @requiresWebsite OR website_origin IS NOT NULL)
            ), input AS (
                SELECT request_key, max(document_id) AS document_id, {Fingerprint} AS fingerprint
                FROM eligible lead GROUP BY request_key
            ), stock AS MATERIALIZED (
                SELECT request_key FROM knowledge.professional_publication_stock WHERE request_key = @RequestKey
            )
            SELECT DISTINCT lead.request_key AS "RequestKey", siren AS "Siren", employer_name AS "EmployerName",
                usage_name AS "UsageName", website_origin AS "WebsiteOrigin", given_name AS "GivenName", family_name AS "FamilyName",
                after_on::timestamp AS "AfterOn", EXISTS (SELECT FROM stock) AS "Documented"
            FROM eligible lead JOIN input USING (request_key)
            JOIN knowledge.enrichment_request request ON request.request_key = input.request_key
                AND (request.input_revision, request.documentary_input) = (input.document_id, input.fingerprint)
            WHERE (request.kind,request.lease_token,request.input_revision,request.documentary_generation) =
                (@Kind,@LeaseToken,@InputRevision,@DocumentaryGeneration)
              AND request.lease_expires_at > clock_timestamp()
            LIMIT 2
            """, new { claim.Kind, claim.RequestKey, claim.LeaseToken, claim.InputRevision, claim.DocumentaryGeneration, requiresWebsite },
            tx, cancellationToken: token))).ToArray();
        return new(leads.Select(row => row.ToLead()).ToArray(), leads.Any(row => row.Documented));
    }

    internal async Task<string> FinishAsync(ProfessionalAffiliationSearch.Lead? lead, string outcome, DateTimeOffset now,
        DateTimeOffset? blockedUntil, CancellationToken token)
    {
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, claim.Kind, token);
        if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token))
        {
            // Retry-After belongs to the provider even if the request changed during the call.
            if (blockedUntil is not null)
            {
                await EnrichmentQueue.FinishAsync(db, tx, claim, "rate-limited", blockedUntil, true, token,
                    nextCycle: blockedUntil.Value.AddDays(1), blockedUntil: blockedUntil);
                await tx.CommitAsync(token);
            }
            return "superseded";
        }
        var current = await ReadCurrentAsync(tx, token);
        if (current.Documented)
            outcome = "documented";
        else if (current.Leads.Length > 1)
            outcome = "lead-ambiguous";
        else if (current.Lead is null || current.Lead != lead)
            outcome = "lead-unavailable";
        DateTimeOffset? next = outcome switch
        {
            "documented" or "lead-unavailable" => null,
            "rate-limited" => blockedUntil,
            "search-partial" => now,
            "incomplete-search" or "lead-ambiguous" => now.AddDays(7),
            _ => now.AddDays(30)
        };
        var finished = await EnrichmentQueue.FinishAsync(db, tx, claim, outcome, next, outcome == "rate-limited", token,
            nextCycle: blockedUntil?.AddDays(1), blockedUntil: blockedUntil);
        await tx.CommitAsync(token);
        return finished ? outcome : "superseded";
    }
}
