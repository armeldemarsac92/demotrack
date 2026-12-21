using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// The same current employer proofs feed the episode policy and the public evidence.
internal static class PositionEmployers
{
    // The active employment view owns the identity and mandate qualification.
    // Expand it only once when this page contains a candidate parliamentary job.
    internal const string ParliamentaryEmployers = """
        WITH requested AS MATERIALIZED (
            SELECT array_agg(observation_id) AS ids
            FROM ingestion.position_observation
            WHERE observation_id = ANY(@ids) AND read_model.parliamentary_job(title)
            HAVING count(*) > 0
        ), matched AS MATERIALIZED (
            SELECT employment.observation_id, elected.entity_id, elected.display_name, employment.chamber,
                   employment.employer_observation_id, employment.employer_position_observation_id
            FROM requested
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.graph_employments() AS job
                WHERE job.observation_id = ANY(requested.ids) OFFSET 0
            ) AS employment
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(employment.person_id) AS worker
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(employment.employer_person_id) AS elected
            WHERE worker.kind = 'person' AND elected.kind = 'person' AND worker.entity_id <> elected.entity_id
        )
        """;

    internal const string CorporateBoundPositions = """
        SELECT position_observation_id AS observation_id FROM read_model.corporate_mandate_organization
        WHERE legal_unit_id = ANY(@members)
        """;

    public static async Task<Dictionary<long, PositionParticipants>> ResolveAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, DeclaredActivity[] roles, CancellationToken token)
    {
        var ids = roles.SelectMany(r => new[] { r.PersonId, r.OrganizationId }).Distinct().ToArray();
        var roots = (await connection.QueryAsync<(Guid Observed, Guid Public)>(new CommandDefinition("""
            SELECT member.id, resolved.entity_id
            FROM unnest(@ids::uuid[]) member(id)
            CROSS JOIN LATERAL read_model.resolve_public_graph_node(member.id) resolved
            """, new { ids }, transaction, commandTimeout: 2, cancellationToken: token)))
            .ToDictionary(item => item.Observed, item => item.Public);

        var jobs = roles.Where(r => r.Kind == "professional").Select(r => r.ObservationId).ToArray();
        var employers = jobs.Length == 0 ? [] : (await connection.QueryAsync<(long Id, Guid Employer)>(
            new CommandDefinition(ParliamentaryEmployers + "\n" + """
                SELECT employment.observation_id, employment.entity_id
                FROM matched employment
                WHERE EXISTS (SELECT FROM read_model.graph_proof_document WHERE id = employment.employer_observation_id)
                  AND EXISTS (SELECT FROM read_model.graph_proof_document WHERE id = employment.employer_position_observation_id)
                """, new { ids = jobs }, transaction, commandTimeout: 2, cancellationToken: token)))
            .ToDictionary(row => row.Id, row => (Guid?)row.Employer);

        var management = roles.Where(r => r.Kind == "management" && r.Retained != false).Select(r => r.ObservationId).ToArray();
        var units = management.Length == 0 ? [] : (await connection.QueryAsync<(long Id, Guid? Unit, string Siren)>(
            new CommandDefinition(BodaccMandates.BodaccForPositions + "\n" + BodaccMandates.BodaccMandateMatches + "\n" + """
                SELECT mandate.position_observation_id, binding.legal_unit_id, mandate.siren
                FROM matches mandate
                LEFT JOIN read_model.corporate_mandate_organization binding
                  ON (binding.position_observation_id, binding.mandate_batch_id, binding.siren) =
                     (mandate.position_observation_id, mandate.batch_id, mandate.siren)
                """, new { ids = management, limit = management.Length }, transaction, commandTimeout: 2, cancellationToken: token)))
            .ToDictionary(row => row.Id);

        Dictionary<long, PositionParticipants> result = [];
        foreach (var role in roles)
        {
            if (!roots.TryGetValue(role.PersonId, out var holder) || !roots.TryGetValue(role.OrganizationId, out var organization))
                continue;
            var mandate = units.GetValueOrDefault(role.ObservationId);
            result.Add(role.ObservationId, new(holder, organization, employers.GetValueOrDefault(role.ObservationId),
                mandate.Unit, mandate.Siren));
        }
        return result;
    }
}
