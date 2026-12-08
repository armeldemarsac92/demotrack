using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class LegalUnitIdentityResolution
{
    public const string Method = "exact_legal_unit_siren";
    private const int Version = 1;

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string? siren,
        CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction,
            cancellationToken: token));
        var evidence = (await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(
            ReadProofs + (siren is null ? "" : ScopeProofs), new { siren }, transaction, cancellationToken: token))).AsList();
        var previous = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT claimant_id FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
              AND (@siren IS NULL OR reference_id = @siren)
            """, new { Method, Version, siren }, transaction, cancellationToken: token));
        var affected = evidence.Select(proof => proof.ClaimantId).Union(previous).ToArray();
        await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, evidence, token);
    }

    private const string ReadProofs = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, siren AS ReferenceId,
               NULL::bigint AS ContradictionObservationId
        FROM read_model.lobbying_legal_unit_proof
        """;

    private const string ScopeProofs = """

        WHERE siren = @siren
          AND canonical_id = (
              SELECT id FROM knowledge.identity
              WHERE (source, kind, source_entity_id) = ('entreprises', 'organization', 'entreprises:siren:' || @siren)
          )
          AND alias_id = (
              SELECT id FROM knowledge.identity
              WHERE (source, kind, source_entity_id) = ('lobbying', 'organization', 'lobbying:org:SIREN:' || @siren)
          )
        """;
}
