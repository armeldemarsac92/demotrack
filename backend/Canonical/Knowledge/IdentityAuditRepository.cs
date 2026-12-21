using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.IdentityCandidateAudit;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityAuditRepository(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? parameters = null) =>
        new(sql, parameters, transaction, cancellationToken: token);

    internal sealed record Cursor(Guid? After, long? Bucket, long? Inputs, bool Recent);

    internal Task<Cursor?> LockCursorAsync(bool scheduled) =>
        connection.QuerySingleOrDefaultAsync<Cursor>(Command("""
            SELECT last_id AS "After", last_bucket AS "Bucket", inputs AS "Inputs",
                   coalesce(started_at > statement_timestamp() - interval '1 day', false) AS "Recent"
            FROM knowledge.identity_audit_cursor WHERE singleton FOR UPDATE
            """ + (scheduled ? " SKIP LOCKED" : "")));

    internal Task<long> ReviewInputsAsync() => connection.QuerySingleAsync<long>(Command("""
        SELECT knowledge.identity_review_inputs(@ConsumerName)
        """, new { IdentityProjection.ConsumerName }));

    // The bucket keeps repeated names on the same audit page. Only the name
    // and the observation keys are used for proposing a comparison.
    internal async Task<Subject[]> ReadPageAsync(Guid? after, long? bucket, int size)
    {
        await connection.ExecuteAsync(Command("SET LOCAL jit = off"));
        var rows = await connection.QueryAsync<Subject>(Command("""
            SELECT i.id, p.normalized_name AS Name,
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

    // Check publication once per spelling and page, after eliminating unrelated
    // candidates. A proven group contributes at most one witness to a result.
    internal Task<IEnumerable<Member>> MembersAsync(string[] names) =>
        connection.QueryAsync<Member>(Command("""
            WITH names AS MATERIALIZED (
                SELECT unnest(@names) COLLATE "C" AS name_key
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
            )
            SELECT entity_id AS Id, members.observation_id AS ObservationId, name_key AS Name, representative_id AS RepresentativeId,
                   birth.value::timestamp AS BirthValue, birth.precision AS BirthPrecision
            FROM members
            LEFT JOIN read_model.admitted_origin origin USING (observation_id)
            LEFT JOIN ingestion.person_birth_date birth ON birth.observation_id = coalesce(origin.origin_id, members.observation_id)
            """, new { names }));

    internal sealed record Subject(Guid Id, string? Name, long Bucket);
    internal sealed record Spelling(string Name, Array Alternatives);
    internal sealed record Member(Guid Id, long ObservationId, string Name, Guid RepresentativeId,
        DateTime? BirthValue, string? BirthPrecision)
    {
        // A disagreement at a shared precision can rule out a lead. Agreement
        // does not change the evidence required to confirm a public identity.
        internal bool CanMatch(Member other)
        {
            if (BirthValue is not { } left || other.BirthValue is not { } right)
                return true;
            if (left.Year != right.Year)
                return false;
            if (BirthPrecision == "year" || other.BirthPrecision == "year")
                return true;
            return left.Month == right.Month &&
                (BirthPrecision == "month" || other.BirthPrecision == "month" || left.Day == right.Day);
        }
    }

    internal async Task<HashSet<(Guid Owner, Guid Target)>> VisiblePairsAsync(Review[] reviews)
    {
        var pairs = reviews.Where(review => review.Outcome == "overflow")
            .SelectMany(review => review.Candidates
                .Where(hit => hit.MemberId == hit.RepresentativeId)
                .Select(hit => (Owner: review.Id, Target: hit.MemberId))).ToArray();
        if (pairs.Length == 0)
            return [];

        var visible = await connection.QueryAsync<(Guid, Guid)>(Command($$"""
            {{DirectoryVisibility.CurrentDirectoryRevisions}}, direct AS MATERIALIZED (
                SELECT person.entity_id FROM unnest(@ids) AS target(id)
                {{DirectoryVisibility.VisiblePersonById}}
            )
            SELECT pair.owner, pair.member
            FROM unnest(@owners, @members) AS pair(owner, member)
            JOIN direct ON direct.entity_id = pair.member
            WHERE NOT read_model.identity_link_excluded(pair.owner, pair.member)
            """, new
        {
            ids = pairs.Select(pair => pair.Target).Distinct().ToArray(),
            owners = pairs.Select(pair => pair.Owner).ToArray(),
            members = pairs.Select(pair => pair.Target).ToArray()
        }));
        return visible.ToHashSet();
    }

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
