using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.RegionalCouncilProjection;

namespace Demotrack.Canonical.Knowledge;

internal sealed class RegionalCouncilRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

    internal async Task<string[]> LockAsync(ProjectionChange change)
    {
        var codes = (await db.QueryAsync<string>(Command(ChangedCodes, change))).ToArray();
        if (codes.Length != 0)
            await db.ExecuteAsync(Command("""
                SELECT pg_advisory_xact_lock(hashtextextended(code, 514))
                FROM unnest(@codes::text[]) AS touched(code) ORDER BY code
                """, new { codes }));
        return codes;
    }

    // Read after acquiring the locks. A previous edition or a withdrawn
    // observation can still be an endpoint of a decision to supersede.
    internal async Task<long[]> ObservationsAsync(string[] codes) =>
        (await db.QueryAsync<long>(Command("""
            SELECT observation_id FROM ingestion.organization_observation
            WHERE organization_kind = 'regional_council' AND registry_identifiers[1] = ANY(@codes)
            """, new { codes }))).ToArray();

    internal async Task<List<Witness>> WitnessesAsync(string[] codes) =>
        (await db.QueryAsync<Witness>(Command("""
            SELECT proof.entity_id AS "Entity", proof.observation_id AS "Observation",
                   proof.reference_id AS "Code", detail.registry_authority AS "Authority",
                   proof.source, d.producer, d.sha256, d.url
            FROM knowledge.regional_council_identifier_proof proof
            JOIN ingestion.organization_observation detail USING (observation_id)
            JOIN ingestion.batch b ON b.id = detail.batch_id
            LEFT JOIN ingestion.observation_document linked ON linked.observation_id = detail.observation_id
            JOIN ingestion.document d ON d.id = coalesce(linked.document_id, b.document_id)
            WHERE proof.reference_id = ANY(@codes)
            """, new { codes }))).AsList();

    private const string ChangedCodes = """
        WITH inputs AS NOT MATERIALIZED (
            SELECT observation_id, batch_id FROM ingestion.organization_observation
            WHERE organization_kind = 'regional_council'
        ),
        """ + "\n" + ProjectionChange.ChangedObservations + "\n" + """
        , affected AS (
            SELECT c.id FROM changed c
            UNION ALL
            -- A displaced or promoted representative of the same identity
            -- may attest another territory in a different published scope.
            SELECT other.observation_id FROM changed c
            JOIN ingestion.organization_observation affected ON affected.observation_id = c.id
            JOIN knowledge.identity_evidence owner ON owner.observation_id = c.id
            JOIN knowledge.identity_evidence other ON other.entity_id = owner.entity_id
            WHERE affected.organization_kind = 'regional_council'
        )
        SELECT DISTINCT council.registry_identifiers[1]
        FROM affected entry JOIN ingestion.organization_observation council ON council.observation_id = entry.id
        WHERE council.organization_kind = 'regional_council' AND cardinality(council.registry_identifiers) = 1
          AND council.registry_identifiers[1] IS NOT NULL
        """;
}
