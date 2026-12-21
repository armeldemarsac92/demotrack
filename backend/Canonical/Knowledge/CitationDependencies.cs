using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class CitationDependencies(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    private sealed record Dependency(long? Observation, long Block);

    // An act registration and a holder requiring it share one key even
    // before the first holder exists. Act/role keys still protect citations.
    public async Task<long[]> LockAsync(ProjectionChange change, CancellationToken token)
    {
        async Task<Dependency[]> ReadAsync() =>
            (await connection.QueryAsync<Dependency>(new CommandDefinition(Find, change, transaction,
                cancellationToken: token))).ToArray();

        using var activity = Telemetry.Activities.StartActivity("canonical.citations.select");
        var affected = await ProjectionLocks.AcquireAsync(connection, transaction, ReadAsync, row => row.Block, token);
        activity?.SetTag("demotrack.citations.blocks", affected.Select(row => row.Block).Distinct().Count());
        return affected.Select(row => row.Observation).OfType<long>().Distinct().ToArray();
    }

    internal Task<bool> PublicationPendingAsync(ProjectionChange change, Guid[] pending, CancellationToken token) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition(AffectedActs + "\n" + """
            SELECT EXISTS (
                SELECT FROM ingestion.named_act a JOIN acts USING (observation_id)
                WHERE a.batch_id = ANY(@pending)
                UNION ALL
                SELECT FROM ingestion.act_registration r JOIN acts a ON r.act_id = a.act_id AND a.needs_registration
                WHERE r.batch_id = ANY(@pending)
                UNION ALL
                SELECT FROM ingestion.batch b JOIN knowledge.identity i ON i.source = b.source
                WHERE b.id = ANY(@pending) AND i.id = ANY(@AffectedHolders)
            )
            """, new { change.Batches, change.Scope, change.Key, change.Source, change.AffectedHolders, pending },
            transaction, cancellationToken: token));

    // Follow exact references and proof owners, including the witnesses of
    // superseded editions. Selection does not confer any publication right.
    private const string AffectedActs = """
        WITH RECURSIVE inputs AS NOT MATERIALIZED (
            SELECT observation_id, batch_id FROM ingestion.named_act
            UNION ALL SELECT observation_id, batch_id FROM ingestion.act_registration
        ),
        """ + "\n" + ProjectionChange.ChangedObservations + "\n" + """
        , owners AS (
            SELECT entity_id FROM knowledge.changed_person_link
            UNION SELECT unnest(@AffectedHolders::uuid[])
        ), registrations AS MATERIALIZED (
            SELECT DISTINCT r.act_id FROM changed c JOIN ingestion.act_registration r ON r.observation_id = c.id
        ), seeds AS (
            SELECT c.id AS observation_id FROM changed c
            UNION
            SELECT a.observation_id FROM registrations r
            JOIN ingestion.named_act a ON a.act_id = r.act_id AND a.needs_registration
            UNION
            SELECT a.observation_id FROM owners i
            JOIN knowledge.identity_evidence e ON e.entity_id = i.entity_id
            JOIN ingestion.named_act a ON a.observation_id = e.observation_id
        ), affected(id) AS (
            SELECT observation_id FROM seeds
            UNION
            SELECT next.observation_id FROM affected prior
            CROSS JOIN LATERAL (
                SELECT * FROM ingestion.named_act WHERE observation_id = prior.id LIMIT 1
            ) a
            LEFT JOIN LATERAL (
                SELECT entity_id FROM knowledge.identity_evidence WHERE observation_id = prior.id LIMIT 1
            ) holder ON true
            CROSS JOIN LATERAL (
                SELECT observation_id FROM ingestion.named_act other
                WHERE other.role = a.role AND other.act_id = ANY(a.cited_acts || a.act_id)
                UNION ALL
                SELECT observation_id FROM ingestion.named_act other
                WHERE cardinality(other.cited_acts) > 0 AND other.role = a.role AND other.cited_acts @> ARRAY[a.act_id]
                UNION ALL
                SELECT other.observation_id FROM (
                    SELECT holder.entity_id AS id
                    UNION ALL SELECT canonical_id FROM knowledge.confirmed_identity_pair WHERE alias_id = holder.entity_id
                    UNION ALL SELECT alias_id FROM knowledge.confirmed_identity_pair WHERE canonical_id = holder.entity_id
                ) member
                CROSS JOIN LATERAL (
                    SELECT observation_id FROM knowledge.identity_evidence WHERE entity_id = member.id OFFSET 0
                ) evidence
                CROSS JOIN LATERAL (
                    SELECT observation_id FROM ingestion.named_act WHERE observation_id = evidence.observation_id LIMIT 1
                ) other
            ) next
        ), acts AS MATERIALIZED (
            SELECT a.observation_id, a.act_id, a.role, a.cited_acts, a.needs_registration
            FROM affected entry
            CROSS JOIN LATERAL (
                SELECT * FROM ingestion.named_act WHERE observation_id = entry.id LIMIT 1
            ) a
        )
        """;

    private const string Find = AffectedActs + "\n" + """
        SELECT DISTINCT a.observation_id AS "Observation",
               hashtextextended(jsonb_build_array(ref, a.role)::text, 513247) AS "Block"
        FROM acts a CROSS JOIN LATERAL unnest(a.cited_acts || a.act_id) ref
        UNION ALL
        -- A registration is a dependency, never evidence of a holder.
        SELECT NULL::bigint, hashtextextended(act_id, 513248)
        FROM (
            SELECT act_id FROM registrations
            UNION SELECT act_id FROM acts WHERE needs_registration
        ) catalogue
        """;
}
