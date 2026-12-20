using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class CitationDependencies(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    private sealed record Dependency(long? Observation, long Block);

    // An act registration and a holder requiring it share one key even
    // before the first holder exists. Act/role keys still protect citations.
    // Reacquire the complete set in order if a concurrent commit expands it.
    public async Task<long[]> LockAsync(ProjectionChange change, CancellationToken token)
    {
        async Task<Dependency[]> ReadAsync() =>
            (await connection.QueryAsync<Dependency>(new CommandDefinition(Find, change, transaction,
                cancellationToken: token))).ToArray();

        using var activity = Telemetry.Activities.StartActivity("canonical.citations.select");
        var affected = await ReadAsync();
        const string point = "citation_dependencies";
        while (affected.Length != 0)
        {
            var blocks = affected.Select(row => row.Block).ToHashSet();
            await transaction.SaveAsync(point, token);
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT pg_advisory_xact_lock(key)
                FROM unnest(@keys::bigint[]) AS ordered(key) ORDER BY key
                """, new { keys = blocks.Order().ToArray() }, transaction, cancellationToken: token));

            affected = await ReadAsync();
            if (affected.All(row => blocks.Contains(row.Block)))
            {
                await transaction.ReleaseAsync(point, token);
                activity?.SetTag("demotrack.citations.blocks", blocks.Count);
                return affected.Select(row => row.Observation).OfType<long>().Distinct().ToArray();
            }

            await transaction.RollbackAsync(point, token);
            await transaction.ReleaseAsync(point, token);
        }

        activity?.SetTag("demotrack.citations.blocks", 0);
        return [];
    }

    // Follow exact references and proof owners, including the witnesses of
    // superseded editions. Selection does not confer any publication right.
    private const string Find = """
        WITH RECURSIVE inputs AS NOT MATERIALIZED (
            SELECT observation_id, batch_id FROM ingestion.named_act
            UNION ALL SELECT observation_id, batch_id FROM ingestion.act_registration
        ),
        """ + "\n" + ProjectionChange.ChangedObservations + "\n" + """
        , owners AS (
            SELECT DISTINCT endpoint.id AS entity_id FROM knowledge.identity_candidate d
            CROSS JOIN LATERAL (VALUES (d.claimant_id), (d.subject_id)) endpoint(id)
            WHERE d.changed_in = pg_current_xact_id_if_assigned() AND d.method <> 'named_document_citation'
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
                    UNION ALL SELECT claimant_id FROM knowledge.identity_candidate
                        WHERE subject_id = holder.entity_id AND state = 'confirmed'
                    UNION ALL SELECT subject_id FROM knowledge.identity_candidate
                        WHERE claimant_id = holder.entity_id AND state = 'confirmed'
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
