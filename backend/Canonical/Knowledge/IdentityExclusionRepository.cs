using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.IdentityExclusions;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityExclusionRepository(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? parameters = null) =>
        new(sql, parameters, transaction, cancellationToken: token);

    internal Task LockAsync() => connection.ExecuteAsync(Command(IdentityOperations.ResolutionLock));

    internal Task<(int Changed, bool Conflict)> ApplyPairsAsync(bool restore, IdentityPair[] pairs, string defaultReason) =>
        connection.QuerySingleAsync<(int, bool)>(Command(InputPairs + PairConflicts + (restore ? RestorePairs : RevokePairs) + ConflictResult, new
        {
            kinds = pairs.Select(pair => pair.Kind).ToArray(),
            leftSources = pairs.Select(pair => pair.Left!.Source).ToArray(),
            leftIds = pairs.Select(pair => pair.Left!.SourceEntityId).ToArray(),
            rightSources = pairs.Select(pair => pair.Right!.Source).ToArray(),
            rightIds = pairs.Select(pair => pair.Right!.SourceEntityId).ToArray(),
            reasons = pairs.Select(pair => pair.Reason ?? defaultReason).ToArray()
        }));

    internal async Task<(int Changed, bool Conflict)> ApplyGroupAsync(bool restore, Guid? id, string key, string? kind, Guid reviewId)
    {
        if (restore)
            return await connection.QuerySingleAsync<(int, bool)>(Command(RestoreGroup, new { id, key, kind, reviewId }));

        var candidates = (await connection.QueryAsync<(Guid Id, string Kind, Guid? Equivalent)>(Command("""
            SELECT i.id, i.kind, read_model.equivalent_organization_anchor(CASE WHEN i.kind = 'organization' THEN i.id END)
            FROM knowledge.identity i
            WHERE (@kind::text IS NULL OR @kind = i.kind)
              AND (i.id = @id OR (@id::uuid IS NULL AND i.source_entity_id = @key))
            """, new { id, key, kind }))).ToArray();
        var reader = new GraphIdentityReads(connection, transaction, token);
        var visible = await reader.ResolveAsync(candidates.Select(candidate => candidate.Id).ToArray());
        var anchors = candidates.Where(candidate => visible.TryGetValue(candidate.Id, out var node) &&
                node.Kind == candidate.Kind && (candidate.Kind != "organization" || node.Id == (candidate.Equivalent ?? candidate.Id)))
            .Select(candidate => visible[candidate.Id]).DistinctBy(node => node.Id).ToArray();
        if (anchors.Length != 1)
            return (0, false);
        var anchor = anchors[0];
        var members = (await reader.ScopesAsync([(anchor.Id, anchor.Kind)], 0)).Single().Members;
        return await connection.QuerySingleAsync<(int, bool)>(Command(RevokeGroup + ConflictResult,
            new { anchorId = anchor.Id, members, reviewId }));
    }

    private const string InputPairs = """
        WITH supplied AS (
            SELECT *, (left_source COLLATE "C", left_id COLLATE "C") <
                (right_source COLLATE "C", right_id COLLATE "C") AS ordered
            FROM unnest(@kinds, @leftSources, @leftIds, @rightSources, @rightIds, @reasons) WITH ORDINALITY
                AS pair(entity_kind, left_source, left_id, right_source, right_id, reason, ordinal)
        ), normalized AS (
            SELECT (CASE WHEN ordered THEN left_source ELSE right_source END) COLLATE "C" AS left_source,
                   (CASE WHEN ordered THEN left_id ELSE right_id END) COLLATE "C" AS left_id,
                   (CASE WHEN ordered THEN right_source ELSE left_source END) COLLATE "C" AS right_source,
                   (CASE WHEN ordered THEN right_id ELSE left_id END) COLLATE "C" AS right_id,
                   entity_kind, reason, ordinal FROM supplied
        ), pairs AS (
            SELECT DISTINCT ON (entity_kind, left_source, left_id, right_source, right_id)
                entity_kind, left_source, left_id, right_source, right_id, reason
            FROM normalized ORDER BY entity_kind, left_source, left_id, right_source, right_id, ordinal
        )
        """;

    private const string PairConflicts = """
        , conflicts AS (
            SELECT FROM pairs JOIN knowledge.identity_exclusion x USING (entity_kind, left_source, left_id, right_source, right_id)
            WHERE x.restored_at IS NULL AND x.review_id IS NOT NULL
        )
        """;

    private const string ConflictResult = """

        SELECT count(*)::int, EXISTS (SELECT FROM conflicts) FROM changed
        """;

    private const string RevokePairs = """
        , changed AS (
            INSERT INTO knowledge.identity_exclusion (entity_kind, left_source, left_id, right_source, right_id, reason)
            SELECT entity_kind, left_source, left_id, right_source, right_id, reason FROM pairs
            WHERE NOT EXISTS (SELECT FROM conflicts)
            ON CONFLICT (entity_kind, left_source, left_id, right_source, right_id) WHERE restored_at IS NULL DO NOTHING
            RETURNING 1
        )
        """;

    private const string RestorePairs = """
        , changed AS (
            UPDATE knowledge.identity_exclusion x SET restored_at = clock_timestamp(), restoration_reason = pair.reason
            FROM pairs pair WHERE x.restored_at IS NULL AND x.review_id IS NULL
              AND NOT EXISTS (SELECT FROM conflicts)
              AND x.entity_kind = pair.entity_kind
              AND (x.left_source, x.left_id, x.right_source, x.right_id) =
                  (pair.left_source, pair.left_id, pair.right_source, pair.right_id)
            RETURNING 1
        )
        """;

    // Resolve the public graph group, including an alias or the historical source key.
    // Capture all of its published member pairs in a single review.
    private const string RevokeGroup = """
        WITH anchor AS MATERIALIZED (
            SELECT id, kind, source_entity_id FROM knowledge.identity WHERE id = @anchorId
        ), members AS MATERIALIZED (
            SELECT DISTINCT anchor.kind AS entity_kind, p.source COLLATE "C" AS source, p.source_entity_id COLLATE "C" AS source_entity_id
            FROM anchor
            CROSS JOIN unnest(@members::uuid[]) member(id)
            CROSS JOIN LATERAL (
                SELECT p.source, p.source_entity_id FROM read_model.published_identity p
                WHERE p.entity_id = member.id AND p.kind = anchor.kind
                  AND (anchor.kind <> 'organization' OR member.id = anchor.id
                       OR read_model.equivalent_organization_anchor(member.id) = anchor.id)
                LIMIT 1
            ) p
        ), pairs AS MATERIALIZED (
            SELECT l.entity_kind, l.source AS left_source, l.source_entity_id AS left_id,
                   r.source AS right_source, r.source_entity_id AS right_id
            FROM members l JOIN members r ON (l.source, l.source_entity_id) < (r.source, r.source_entity_id)
        ), conflicts AS (
            SELECT FROM pairs JOIN knowledge.identity_exclusion x USING (entity_kind, left_source, left_id, right_source, right_id)
            WHERE x.restored_at IS NULL
        ), changed AS (
            INSERT INTO knowledge.identity_exclusion
                (entity_kind, left_source, left_id, right_source, right_id, reason, review_id, review_key)
            SELECT entity_kind, left_source, left_id, right_source, right_id,
                'Révocation du rapprochement par l’opérateur', @reviewId, anchor.source_entity_id
            FROM pairs CROSS JOIN anchor
            WHERE NOT EXISTS (SELECT FROM conflicts)
            RETURNING 1
        )
        """;

    // Source identities keep their keys after the public group has been split or withdrawn.
    // Only the review that recorded the exclusions may lift them as a group.
    private const string RestoreGroup = """
        WITH requested AS MATERIALIZED (
            SELECT kind, source, source_entity_id FROM knowledge.identity
            WHERE (@kind::text IS NULL OR kind = @kind) AND (id = @id OR (@id::uuid IS NULL AND source_entity_id = @key))
        ), reviews AS MATERIALIZED (
            SELECT DISTINCT x.review_id FROM knowledge.identity_exclusion x
            WHERE x.review_id IS NOT NULL AND (@kind::text IS NULL OR x.entity_kind = @kind)
              AND (x.review_id = @id OR x.review_key = @key OR EXISTS (
                SELECT FROM requested i WHERE i.kind = x.entity_kind AND (i.source, i.source_entity_id) IN
                    ((x.left_source, x.left_id), (x.right_source, x.right_id))
            ))
            AND EXISTS (SELECT FROM knowledge.identity_exclusion pending
                        WHERE pending.review_id = x.review_id AND pending.restored_at IS NULL)
        ), changed AS (
            UPDATE knowledge.identity_exclusion x SET restored_at = clock_timestamp(),
                restoration_reason = 'Levée explicite du groupe par l’opérateur'
            WHERE x.restored_at IS NULL AND x.review_id IN (SELECT review_id FROM reviews)
              AND (SELECT count(*) FROM reviews) = 1
            RETURNING 1
        )
        SELECT count(*)::int, false FROM changed
        """;
}
