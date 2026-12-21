using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityCandidateAudit(NpgsqlDataSource dataSource)
{
    internal sealed record AuditResult(int Reviewed, int Candidates, int Overflow, bool HasMore);

    // Review public source identities even when a person has no attested office.
    // A name match is only a lead. Existing public proofs can group those leads.
    public async Task<AuditResult> AuditAsync(CancellationToken token, int limit = 500, bool scheduled = false)
    {
        if (limit is < 1 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var activity = Telemetry.Activities.StartActivity("canonical.identity.audit");
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, cancellationToken: token);

        var (after, bucket, previous, recent) = await connection.QuerySingleAsync<(Guid?, long?, long?, bool)>(Command("""
            SELECT last_id, last_bucket, inputs, started_at > statement_timestamp() - interval '1 day'
            FROM knowledge.identity_audit_cursor WHERE singleton FOR UPDATE
            """));
        // Remember the inputs seen at the start of the sweep. If the journal catches
        // up during pagination, a second sweep covers entries before the cursor.
        var inputs = after.HasValue ? previous : await connection.QuerySingleAsync<long>(Command("""
            SELECT (SELECT count(*) FROM events.consumer_receipts WHERE consumer_name = @ConsumerName)
                 + (SELECT count(*) FROM ingestion.withdrawal)
                 + (SELECT count(*) + count(restored_at) FROM knowledge.identity_exclusion)
            """, new { IdentityProjection.ConsumerName }));
        if (scheduled && after is null && recent && previous == inputs)
            return new AuditResult(0, 0, 0, false);

        // Page related names together so each witness needs only one publication check per page.
        // The bucket is only a cursor. Equality is always checked on the actual name.
        await connection.ExecuteAsync(Command("SET LOCAL jit = off"));
        var rows = (await connection.QueryAsync<ReviewRow>(Command("""
            WITH page AS MATERIALIZED (
                SELECT i.id, p.normalized_name COLLATE "C" AS name_key,
                       hashtextextended(coalesce(p.normalized_name, ''), 0) AS bucket
                FROM knowledge.identity i
                LEFT JOIN read_model.projected_identity p ON p.entity_id = i.id AND p.kind = 'person'
                WHERE i.kind = 'person'
                  AND (@after::uuid IS NULL OR (hashtextextended(coalesce(p.normalized_name, ''), 0), i.id) > (@bucket, @after))
                ORDER BY bucket, i.id LIMIT @size
            ), names AS MATERIALIZED (
                SELECT DISTINCT name_key FROM page WHERE name_key IS NOT NULL
            ), matches AS MATERIALIZED (
                SELECT person.entity_id, person.observation_id, names.name_key,
                       CASE WHEN EXISTS (
                           SELECT FROM knowledge.public_link_candidate candidate
                           WHERE candidate.alias_id = person.entity_id
                       ) THEN read_model.directory_visible_anchor(person.entity_id)
                         ELSE person.entity_id END AS anchor_id
                FROM names
                CROSS JOIN LATERAL (
                    SELECT entity_id FROM read_model.projected_identity
                    WHERE kind = 'person' AND normalized_name COLLATE "C" = names.name_key
                    OFFSET 0
                ) projected
                CROSS JOIN LATERAL (
                    SELECT entity_id, observation_id FROM read_model.published_identity
                    WHERE entity_id = projected.entity_id AND kind = 'person'
                      AND normalized_name COLLATE "C" = names.name_key LIMIT 1
                ) person
            ), members AS MATERIALIZED (
                SELECT entity_id, observation_id, name_key,
                       CASE WHEN anchor_id <> entity_id AND EXISTS (
                           SELECT FROM read_model.published_identity visible
                           WHERE visible.entity_id = matches.anchor_id AND visible.kind = 'person'
                       ) THEN anchor_id ELSE entity_id END AS representative_id
                FROM matches
            ), targets AS MATERIALIZED (
                SELECT DISTINCT ON (name_key, representative_id)
                       name_key, representative_id, entity_id, observation_id
                FROM members WHERE name_key <> '' ORDER BY name_key, representative_id, entity_id
            )
            SELECT page.id, self.observation_id AS ObservationId, page.bucket,
                   hit.entity_id AS MemberId, hit.observation_id AS MemberObservationId,
                   hit.representative_id AS RepresentativeId
            FROM page
            LEFT JOIN members self ON self.entity_id = page.id
            LEFT JOIN LATERAL (
                SELECT entity_id, observation_id, representative_id
                FROM targets
                WHERE name_key = self.name_key AND representative_id <> self.representative_id
                ORDER BY representative_id LIMIT 21
            ) hit ON true
            ORDER BY page.bucket, page.id, hit.representative_id
            """, new { after, bucket, size = limit + 1 }))).GroupBy(row => row.Id).ToArray();

        var reviews = rows.Take(limit).Select(group =>
        {
            var head = group.First();
            var candidates = group.Where(row => row.MemberId.HasValue)
                .Select(row => new { row.MemberId, row.MemberObservationId, row.RepresentativeId }).ToArray();
            var outcome = head.ObservationId is null ? "inactive" : candidates.Length switch
            {
                0 => "waiting",
                21 => "overflow",
                _ => "candidate"
            };
            return new
            {
                head.Id,
                head.ObservationId,
                head.Bucket,
                Outcome = outcome,
                Candidates = JsonSerializer.Serialize(candidates)
            };
        }).ToArray();
        await connection.ExecuteAsync(Command("""
            INSERT INTO knowledge.identity_candidate_review
                (entity_id, observation_id, outcome, candidates)
            SELECT id, observation_id, outcome, candidates::jsonb
            FROM unnest(@ids, @observations::bigint[], @outcomes, @candidates)
                AS review(id, observation_id, outcome, candidates)
            ON CONFLICT (entity_id) DO UPDATE SET observation_id = EXCLUDED.observation_id,
                outcome = EXCLUDED.outcome, candidates = EXCLUDED.candidates,
                checked_at = clock_timestamp()
            """, new
        {
            ids = reviews.Select(r => r.Id).ToArray(),
            observations = reviews.Select(r => r.ObservationId).ToArray(),
            outcomes = reviews.Select(r => r.Outcome).ToArray(),
            candidates = reviews.Select(r => r.Candidates).ToArray()
        }));
        var hasMore = rows.Length > limit;
        await connection.ExecuteAsync(Command("""
            UPDATE knowledge.identity_audit_cursor
            SET last_id = @lastId, last_bucket = @lastBucket, inputs = @inputs,
                started_at = CASE WHEN last_id IS NULL THEN transaction_timestamp() ELSE started_at END
            WHERE singleton
            """, new
        {
            inputs,
            lastId = hasMore ? (Guid?)reviews[^1].Id : null,
            lastBucket = hasMore ? (long?)reviews[^1].Bucket : null
        }));
        await transaction.CommitAsync(token);
        activity?.SetTag("demotrack.identity.reviewed", reviews.Length);
        return new AuditResult(reviews.Length, reviews.Count(r => r.Outcome == "candidate"),
            reviews.Count(r => r.Outcome == "overflow"), hasMore);
    }

    private sealed record ReviewRow(Guid Id, long? ObservationId, long Bucket,
        Guid? MemberId, long? MemberObservationId, Guid? RepresentativeId);
}
