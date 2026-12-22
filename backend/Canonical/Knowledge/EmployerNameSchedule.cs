using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Discovery handles new evidence and completed pages. A job holding a lease,
// even one that just expired, belongs exclusively to the common retry queue.
internal sealed class EmployerNameSchedule(NpgsqlConnection db, CancellationToken token)
{
    internal async Task<(int Queued, int Remaining)> QueueAsync(int limit)
    {
        var parameters = new { Kind = LegalUnitStockEvidence.RequestKind };
        using var inputs = await db.QueryMultipleAsync(new CommandDefinition(Read, parameters, cancellationToken: token));
        var (now, blocked) = await inputs.ReadSingleAsync<(DateTime, bool)>();
        var unavailable = (await inputs.ReadAsync<string>()).ToHashSet(StringComparer.Ordinal);
        var due = (await inputs.ReadAsync<Entry>()).Where(entry => entry.IsDue(now, blocked, unavailable)).ToList();
        if (due.Count == 0)
            return (0, 0);

        var batch = due.Take(limit).ToArray();
        var queued = await db.ExecuteAsync(new CommandDefinition(Admit, new
        {
            parameters.Kind,
            keys = batch.Select(item => item.Key).ToArray(),
            revisions = batch.Select(item => item.Revision).ToArray(),
            events = batch.Select(item => item.Event).ToArray(),
            fingerprints = batch.Select(item => item.Fingerprint).ToArray(),
            versions = batch.Select(item => item.Version).ToArray()
        }, cancellationToken: token));
        return (queued, due.Count - queued);
    }

    private sealed record Entry(string Key, long Revision, Guid Event, byte[] Fingerprint, string? Version, bool Changed,
        string? Outcome, string? Coverage, DateTime? CheckedAt, int? EmptyAttempts, string? Status,
        Array? Candidates, Array? Available)
    {
        internal bool IsDue(DateTime now, bool blocked, HashSet<string> unavailable)
        {
            if (Changed || Outcome == "partial" && Coverage is "more" or "unknown")
                return true;
            if (Outcome == "rate-limited")
                return !blocked;
            if (Outcome == "no-match" && EmptyAttempts is 1 or 2 && CheckedAt <= now.AddDays(-30))
                return true;
            if (Status is null || Outcome != Status || Candidates is not string[] numbers || Available is not string[] previous)
                return false;

            foreach (var number in numbers)
            {
                var allowed = !unavailable.Contains(number);
                if (previous.Contains(number) != allowed)
                    return true;
            }
            return false;
        }
    }

    private const string Read = """
        SELECT statement_timestamp(), EXISTS (SELECT FROM knowledge.enrichment_provider_cooldown
            WHERE provider = @Kind AND blocked_until > statement_timestamp());
        SELECT siren FROM knowledge.unavailable_employer;
        SELECT i.request_key AS "Key", i.revision, i.event_id AS "Event", i.fingerprint,
            q.xmin::text AS "Version", q.documentary_input IS DISTINCT FROM i.fingerprint AS "Changed",
            q.outcome, s.provider_coverage AS "Coverage", s.checked_at AS "CheckedAt",
            s.empty_attempts AS "EmptyAttempts", s.status, s.provider_sirens AS "Candidates", s.sirens AS "Available"
        FROM knowledge.employer_input AS i
        LEFT JOIN knowledge.employer_search AS s USING (request_key)
        LEFT JOIN knowledge.enrichment_request AS q ON q.kind = @Kind AND q.request_key = i.request_key
        WHERE q.next_attempt_at IS NULL AND q.lease_token IS NULL
          AND q.continuation IS NULL AND q.analysis_budget_wait_usd IS NULL
        ORDER BY q.request_key IS NOT NULL DESC, s.checked_at,
            (cardinality(i.local_sirens) > 0) DESC, i.shared DESC, i.mentions DESC, i.request_key
        """;

    // Match the exact row seen by the reader. A concurrent claim or completion wins.
    // Rank sets the initial priority only. Changing it would invalidate the same admission.
    private const string Admit = """
        WITH chosen AS MATERIALIZED (
            SELECT * FROM unnest(@keys::text[], @revisions::bigint[], @events::uuid[], @fingerprints::bytea[],
                @versions::text[]) WITH ORDINALITY batch(key, revision, event, fingerprint, version, rank)
        )
        INSERT INTO knowledge.enrichment_request AS q
            (kind, request_key, input_revision, admission_event_id, priority, documentary_input)
        SELECT @Kind, key, revision, event, -rank, fingerprint FROM chosen ORDER BY key
        ON CONFLICT (kind, request_key) DO UPDATE
        SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
            documentary_input = EXCLUDED.documentary_input,
            outcome = NULL, next_attempt_at = statement_timestamp(), attempts = 0
        WHERE q.xmin::text = (SELECT version FROM chosen WHERE key = EXCLUDED.request_key)
        """;
}
