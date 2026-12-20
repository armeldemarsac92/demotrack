using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.ReviewedHearingProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class ReviewedHearingRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<string[]> LockAsync(ProjectionChange change)
    {
        var supports = await AffectedSupportsAsync(change);
        if (supports.Length == 0)
            return supports;

        // Recheck only participating lines after the shared publication lock.
        await db.ExecuteAsync(Command("""
            SELECT pg_advisory_xact_lock(CASE WHEN to_regclass('knowledge.identity_publication_link') IS NOT NULL
                THEN hashtextextended('demotrack.identity_publication', 0) ELSE 501794120947239668 END)
            """, new { }));
        return await AffectedSupportsAsync(change);
    }

    internal async Task<string[]> AffectedSupportsAsync(ProjectionChange change)
    {
        if (!await db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM knowledge.document_support WHERE reviewed_split_reference IS NOT NULL)
            """, new { })))
            return [];

        return (await db.QueryAsync<string>(Command(Find, change))).ToArray();
    }

    internal async Task<List<Witness>> WitnessesAsync(string[] supports) =>
        (await db.QueryAsync<Witness>(Command("""
            SELECT role.document_id AS "DocumentId", role.hearing_review_id AS "HearingReviewId", role.attempt_id AS "AttemptId",
                   role.reference_id AS "ReferenceId", role.observation_id AS "ObservationId", role.person_id AS "PersonId",
                   role.holder_name AS "HolderName", role.organization AS "Organization", role.ordinal AS "Ordinal"
            FROM unnest(@supports::text[]) selected(key)
            CROSS JOIN LATERAL (
                SELECT * FROM knowledge.reviewed_hearing_role WHERE support_key = selected.key OFFSET 0
            ) role
            """, new { supports }))).AsList();

    internal async Task<IdentityDirections> AnchorsAsync(Guid[] ids) => new(ids.Length == 0 ? [] :
        (await db.QueryAsync<(Guid Root, Guid Alias)>(Command("""
            SELECT canonical_id, alias_id FROM read_model.reviewed_hearing_independent_anchors(@ids)
            """, new { ids }))).ToHashSet());

    internal async Task<HashSet<(Guid Root, Guid Alias)>> ExcludedAsync((Guid Root, Guid Alias)[] pairs) =>
        pairs.Length == 0 ? [] : (await db.QueryAsync<(Guid Root, Guid Alias)>(Command("""
            SELECT pair.canonical, pair.alias
            FROM unnest(@canonicals, @aliases) pair(canonical, alias)
            WHERE read_model.reviewed_hearing_excluded(pair.canonical, pair.alias)
            """, new { canonicals = pairs.Select(p => p.Root).ToArray(), aliases = pairs.Select(p => p.Alias).ToArray() }))).ToHashSet();

    internal async Task<long[]> PreviousObservationsAsync(string[] supports) =>
        (await db.QueryAsync<long>(Command("""
            SELECT DISTINCT o.id
            FROM unnest(@supports::text[]) selected(key)
            JOIN knowledge.document_support s ON s.external_id = selected.key
            JOIN ingestion.batch b ON (b.source, b.publication_scope) = (s.source, s.scope)
            JOIN ingestion.observation o ON (o.batch_id, o.external_id) = (b.id, s.external_id)
            WHERE EXISTS (
                SELECT FROM knowledge.identity_candidate c
                WHERE (c.method, c.rule_version) = (@Method, 1) AND c.claim_observation_id = o.id
                UNION ALL
                SELECT FROM knowledge.identity_candidate c
                WHERE (c.method, c.rule_version) = (@Method, 1) AND c.decision_observation_id = o.id
            )
            """, new { supports, Method }))).ToArray();

    // Follow exact edition, evidence and holder keys, including retired proofs.
    // Potential independent links identify dependencies only; publication is
    // evaluated separately against the independently visible proofs.
    private const string Find = """
        WITH RECURSIVE inputs AS NOT MATERIALIZED (
            SELECT id AS observation_id, batch_id FROM ingestion.observation
        ),
        """ + ProjectionChange.ChangedObservations + """
        , touched AS MATERIALIZED (
            SELECT DISTINCT id FROM changed
        ), scopes AS MATERIALIZED (
            SELECT b.source, b.publication_scope FROM ingestion.batch b
            WHERE @Scope::text IS NULL AND (b.id = ANY(@Batches) OR b.source = @Source)
            UNION
            SELECT b.source, b.publication_scope FROM touched c JOIN ingestion.observation o ON o.id = c.id
            JOIN ingestion.batch b ON b.id = o.batch_id
        ), anchors AS MATERIALIZED (
            SELECT d.claimant_id, d.subject_id FROM knowledge.identity_candidate d
            WHERE d.changed_in = pg_current_xact_id_if_assigned() AND d.method = 'named_document_citation'
            UNION
            SELECT d.claimant_id, d.subject_id FROM touched c JOIN knowledge.identity_candidate d ON d.claim_observation_id = c.id
            WHERE d.state = 'confirmed' AND d.method <> 'reviewed_assembly_hearing_split'
            UNION
            SELECT d.claimant_id, d.subject_id FROM touched c JOIN knowledge.identity_candidate d ON d.decision_observation_id = c.id
            WHERE d.state = 'confirmed' AND d.method <> 'reviewed_assembly_hearing_split'
        ), owners AS MATERIALIZED (
            SELECT entity_id AS id FROM knowledge.changed_person_link WHERE method <> 'reviewed_assembly_hearing_split'
            UNION SELECT unnest(@AffectedHolders::uuid[])
            UNION
            SELECT e.entity_id FROM touched c JOIN knowledge.identity_evidence e ON e.observation_id = c.id
            UNION
            SELECT p.person_id FROM touched c JOIN knowledge.position p ON p.observation_id = c.id
            UNION
            SELECT endpoint.id FROM anchors d CROSS JOIN LATERAL (VALUES (d.claimant_id), (d.subject_id)) endpoint(id)
            UNION
            SELECT i.id FROM knowledge.identity_exclusion exclusion
            CROSS JOIN LATERAL (VALUES (exclusion.left_source, exclusion.left_id), (exclusion.right_source, exclusion.right_id)) endpoint(source, key)
            JOIN knowledge.identity i ON (i.source, i.kind, i.source_entity_id) = (endpoint.source, 'person', endpoint.key)
            WHERE exclusion.changed_in = pg_current_xact_id_if_assigned()
        ), members(id) AS (
            SELECT owners.id FROM owners JOIN knowledge.identity i ON i.id = owners.id AND i.kind = 'person'
            UNION
            SELECT neighbor.id FROM members member
            CROSS JOIN LATERAL (
                SELECT canonical_id AS id FROM knowledge.public_link_candidate WHERE alias_id = member.id
                UNION ALL
                SELECT alias_id FROM knowledge.public_link_candidate WHERE canonical_id = member.id
            ) neighbor
        ), seeds AS (
            SELECT s.external_id FROM scopes c JOIN knowledge.document_support s
                ON (s.source, s.scope) = (c.source, c.publication_scope)
            WHERE s.reviewed_split_reference IS NOT NULL
            UNION
            SELECT s.external_id FROM members member
            JOIN knowledge.identity i ON i.id = member.id
            JOIN knowledge.document_support s ON (s.source, s.person_key) = (i.source, i.source_entity_id)
            WHERE s.reviewed_split_reference IS NOT NULL
            UNION
            SELECT s.external_id FROM owners owner
            JOIN knowledge.identity i ON i.id = owner.id AND i.kind = 'organization'
            JOIN knowledge.document_support s ON (s.source, s.organization_key) = (i.source, i.source_entity_id)
            WHERE s.reviewed_split_reference IS NOT NULL
            UNION
            SELECT s.external_id FROM knowledge.document_support s
            WHERE s.reviewed_split_reference IS NOT NULL AND s.changed_in = pg_current_xact_id_if_assigned()
        ), affected(key) AS (
            SELECT external_id FROM seeds
            UNION
            SELECT peer.external_id FROM affected selected
            JOIN knowledge.document_support prior ON prior.external_id = selected.key
            CROSS JOIN LATERAL (
                SELECT external_id FROM knowledge.document_support
                WHERE reviewed_split_reference IS NOT NULL AND (source, person_key) = (prior.source, prior.person_key)
                UNION ALL
                SELECT external_id FROM knowledge.document_support
                WHERE (document_id, hearing_review_id, attempt_id, reviewed_split_reference) =
                      (prior.document_id, prior.hearing_review_id, prior.attempt_id, prior.reviewed_split_reference)
            ) peer
        )
        SELECT key FROM affected
        """;
}
