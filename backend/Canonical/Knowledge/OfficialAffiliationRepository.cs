using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.OfficialAffiliationProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class OfficialAffiliationRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<string[]> LockAsync(ProjectionChange? change)
    {
        async Task<(string Name, long Block)[]> ReadAsync() =>
            (await db.QueryAsync<(string, long)>(Command(change is null ? Recover : ChangedNames, change ?? ProjectionChange.Anchors))).ToArray();

        // Lock either first arrival. A concurrent reference and a mention can
        // be invisible to one another until one of their transactions commits.
        var touched = await ProjectionLocks.AcquireAsync(db, tx, ReadAsync, row => row.Block, token, useRowLocks: true);
        if (touched.Length == 0)
            return [];

        return (await db.QueryAsync<string>(Command("""
            SELECT DISTINCT name FROM ingestion.official_hearing_affiliation_input
            WHERE NOT reference AND name = ANY(@names)
            """, new { names = touched.Select(row => row.Name).ToArray() }))).ToArray();
    }

    internal async Task<string[]> PendingAsync(string[] names) =>
        (await db.QueryAsync<string>(Command("""
            SELECT name FROM knowledge.official_hearing_affiliation_pending WHERE name = ANY(@names)
            UNION
            SELECT proof.name FROM knowledge.official_hearing_affiliation_proof proof
            WHERE proof.name = ANY(@names) AND NOT proof.reference AND knowledge.official_hearing_affiliation_registry_pending(proof.entity_id)
            """, new { names }))).ToArray();

    internal Task SavePendingAsync(string[] ready, string[] waiting) => db.ExecuteAsync(Command("""
        DELETE FROM knowledge.official_hearing_affiliation_recheck WHERE name = ANY(@ready);
        INSERT INTO knowledge.official_hearing_affiliation_recheck(name)
        SELECT unnest(@waiting::text[]) ON CONFLICT DO NOTHING;
        """, new { ready, waiting }));

    internal async Task<long[]> MentionsAsync(string[] names) =>
        (await db.QueryAsync<long>(Command("""
            SELECT observation_id FROM ingestion.official_hearing_affiliation_input
            WHERE name = ANY(@names) AND NOT reference
            """, new { names }))).ToArray();

    internal async Task<List<Witness>> WitnessesAsync(string[] names)
    {
        // A later roster can arrive before the first one was projected.
        // Register only the cited holders. Do not republish the skipped roster.
        await db.ExecuteAsync(Command("""
            INSERT INTO knowledge.identity(id, source, kind, source_entity_id)
            SELECT DISTINCT knowledge.source_identity_uuid(r.source, 'person', r.source_entity_id),
                   r.source, 'person', r.source_entity_id
            FROM ingestion.past_directory_reference r
            WHERE r.name = ANY(@names) AND NOT EXISTS (
                SELECT FROM knowledge.identity_evidence actor WHERE actor.observation_id = r.holder_id)
            ON CONFLICT (source, kind, source_entity_id) DO NOTHING;

            INSERT INTO knowledge.identity_evidence(observation_id, entity_id)
            SELECT DISTINCT r.holder_id, actor.id
            FROM ingestion.past_directory_reference r
            JOIN knowledge.identity actor ON (actor.source, actor.kind, actor.source_entity_id) =
                (r.source, 'person', r.source_entity_id)
            WHERE r.name = ANY(@names) AND NOT EXISTS (
                SELECT FROM knowledge.identity_evidence stored WHERE stored.observation_id = r.holder_id)
            ON CONFLICT (observation_id) DO NOTHING;
            """, new { names }));

        return (await db.QueryAsync<Witness>(Command("""
            SELECT DISTINCT entity_id AS Entity, observation_id AS Observation, name, institution, title,
                   reference, source, competition_scope AS Scope, producer, sha256, url, attested_on::timestamp AS AttestedOn,
                   archived_reference AS ArchivedReference
            FROM knowledge.official_hearing_affiliation_proof WHERE name = ANY(@names) AND attested_on IS NOT NULL
            """, new { names }))).AsList();
    }

    internal async Task<List<(Guid Canonical, Guid Alias)>> AnchorsAsync(Guid[] ids) =>
        ids.Length == 0 ? [] : (await db.QueryAsync<(Guid, Guid)>(Command("""
            SELECT DISTINCT canonical_id, alias_id FROM read_model.official_hearing_affiliation_independent_link
            WHERE canonical_id = ANY(@ids) OR alias_id = ANY(@ids)
            """, new { ids }))).AsList();

    private const string Recover = """
        SELECT name, hashtextextended(name, 518) FROM knowledge.official_hearing_affiliation_recheck
        """;

    private const string ChangedNames = """
        WITH inputs AS NOT MATERIALIZED (
            SELECT id AS observation_id, batch_id FROM ingestion.observation
            WHERE kind IN ('person','organization','position')
        ),
        """ + ProjectionChange.ChangedObservations + """
        , owners AS MATERIALIZED (
            SELECT entity_id AS id FROM knowledge.changed_person_link
            WHERE method NOT IN ('official_position_affiliation','reviewed_assembly_hearing_split')
            UNION SELECT unnest(@AffectedHolders::uuid[])
            UNION
            SELECT endpoint.id FROM knowledge.identity_candidate d
            CROSS JOIN LATERAL (VALUES (d.claimant_id), (d.subject_id)) endpoint(id)
            WHERE d.changed_in = pg_current_xact_id_if_assigned() AND d.method = 'named_document_citation'
            UNION
            SELECT i.id FROM knowledge.identity_exclusion exclusion
            CROSS JOIN LATERAL (VALUES (exclusion.left_source, exclusion.left_id), (exclusion.right_source, exclusion.right_id)) endpoint(source, key)
            JOIN knowledge.identity i ON (i.source, i.kind, i.source_entity_id) = (endpoint.source, 'person', endpoint.key)
            WHERE exclusion.changed_in = pg_current_xact_id_if_assigned()
        ), names AS MATERIALIZED (
            SELECT i.name FROM changed c JOIN ingestion.official_hearing_affiliation_dependency i ON i.observation_id = c.id
            UNION
            SELECT conflict.name FROM changed c JOIN ingestion.directory_holder_conflict conflict ON conflict.conflicting_id = c.id
            UNION
            SELECT old.name FROM ingestion.batch b
            JOIN ingestion.batch prior ON prior.source = b.source AND prior.revision < b.revision
            JOIN ingestion.position_snapshot registered ON registered.batch_id = prior.id
            JOIN ingestion.official_hearing_affiliation_input old ON old.batch_id = prior.id AND old.reference
            WHERE b.id = ANY(@Batches) AND b.publication_scope = ''
            UNION
            SELECT holder.normalized_name FROM changed c JOIN ingestion.person_observation holder ON holder.observation_id = c.id
            JOIN knowledge.official_hearing_affiliation_recheck pending ON pending.name = holder.normalized_name
            UNION
            SELECT holder.normalized_name FROM owners
            JOIN knowledge.identity_evidence evidence ON evidence.entity_id = owners.id
            JOIN ingestion.person_observation holder ON holder.observation_id = evidence.observation_id
        )
        SELECT name, hashtextextended(name, 518) FROM names WHERE name <> ''
        """;
}
