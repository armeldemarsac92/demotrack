using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.IdentityCandidateAudit;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityAuditRepository(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? parameters = null) =>
        new(sql, parameters, transaction, cancellationToken: token);

    internal PersonNameRepository People { get; } = new(connection, transaction, token);

    internal sealed record Cursor(Guid? After, long? Bucket, long? Inputs, bool Recent);

    internal Task<Cursor?> LockCursorAsync(bool scheduled) =>
        connection.QuerySingleOrDefaultAsync<Cursor>(Command("""
            SELECT last_id AS "After", last_bucket AS "Bucket", inputs AS "Inputs",
                   coalesce(started_at > statement_timestamp() - interval '1 day', false) AS "Recent"
            FROM knowledge.identity_audit_cursor WHERE singleton FOR UPDATE
            """ + (scheduled ? " SKIP LOCKED" : "")));

    internal Task<long> ReviewInputsAsync() => connection.QuerySingleAsync<long>(Command("""
        SELECT knowledge.identity_review_inputs(@ConsumerName)
             + (SELECT coalesce(max(id), 0) FROM knowledge.identity_resolution_transition)
        """, new { IdentityProjection.ConsumerName }));

    // The bucket keeps repeated names on the same audit page.
    internal async Task<Subject[]> ReadPageAsync(Guid? after, long? bucket, int size)
    {
        await connection.ExecuteAsync(Command("SET LOCAL jit = off"));
        var rows = await connection.QueryAsync<Subject>(Command("""
            SELECT i.id,
                   hashtextextended(coalesce(p.normalized_name, ''), 0) AS Bucket
            FROM knowledge.identity i
            LEFT JOIN read_model.projected_identity p ON p.entity_id = i.id AND p.kind = 'person'
            WHERE i.kind = 'person'
              AND (@after::uuid IS NULL OR (hashtextextended(coalesce(p.normalized_name, ''), 0), i.id) > (@bucket, @after))
            ORDER BY Bucket, i.id LIMIT @size
            """, new { after, bucket, size }));
        return rows.ToArray();
    }

    internal Task<IEnumerable<Spelling>> SpellingsAsync(string[] names) =>
        connection.QueryAsync<Spelling>(Command("""
            SELECT input.name, ARRAY(
                SELECT DISTINCT p.normalized_name
                FROM read_model.projected_identity p
                WHERE p.kind = 'person'
                  AND knowledge.person_name_blocks(p.normalized_name) && knowledge.person_name_blocks(input.name)
            ) AS Alternatives
            FROM unnest(@names) AS input(name)
            """, new { names }));

    internal sealed record Subject(Guid Id, long Bucket);
    internal sealed record Spelling(string Name, Array Alternatives);

    internal Task SaveAsync(Review[] reviews) => connection.ExecuteAsync(Command("""
        INSERT INTO knowledge.identity_candidate_review
            (entity_id, observation_id, outcome, candidates, rule_version, public_overflow)
        SELECT id, observation_id, outcome, candidates::jsonb, @version, public_overflow
        FROM unnest(@ids, @observations::bigint[], @outcomes, @candidates, @overflow)
            AS review(id, observation_id, outcome, candidates, public_overflow)
        ON CONFLICT (entity_id) DO UPDATE SET observation_id = EXCLUDED.observation_id,
            outcome = EXCLUDED.outcome, candidates = EXCLUDED.candidates,
            checked_at = clock_timestamp(), rule_version = EXCLUDED.rule_version, public_overflow = EXCLUDED.public_overflow
        """, new
    {
        version = RuleVersion,
        overflow = reviews.Select(r => r.PublicOverflow).ToArray(),
        ids = reviews.Select(r => r.Id).ToArray(),
        observations = reviews.Select(r => r.ObservationId).ToArray(),
        outcomes = reviews.Select(r => r.Outcome).ToArray(),
        candidates = reviews.Select(r => JsonSerializer.Serialize(r.Candidates)).ToArray()
    }));

    internal Task SaveCursorAsync(long? inputs, Guid? lastId, long? lastBucket) => connection.ExecuteAsync(Command("""
        UPDATE knowledge.identity_audit_cursor
        SET last_id = @lastId, last_bucket = @lastBucket, inputs = @inputs,
            started_at = CASE WHEN last_id IS NULL THEN transaction_timestamp() ELSE started_at END
        WHERE singleton
        """, new { inputs, lastId, lastBucket }));
}
