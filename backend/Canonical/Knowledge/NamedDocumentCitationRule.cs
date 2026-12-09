using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class NamedDocumentCitationRule
{
    private const string Method = IdentityResolution.NamedDocumentCitation;
    private const int Version = 1;

    public static Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string scope, bool rebuild, CancellationToken token) => source switch
        {
            HatvpMobilityOpinionObservations.Source when scope.Length != 0 && !rebuild =>
                RefreshAsync(connection, transaction, scope, token),
            HatvpMobilityOpinionObservations.Source or EthicsConnector.Source =>
                RefreshAsync(connection, transaction, null, token),
            _ => Task.CompletedTask
        };

    public static Task RefreshWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token) => source is HatvpMobilityOpinionObservations.Source or EthicsConnector.Source
        ? RefreshAsync(connection, transaction, null, token)
        : Task.CompletedTask;

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string? scope, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock,
            transaction: transaction, cancellationToken: token));
        var claimants = (await connection.QueryAsync<Guid>(new CommandDefinition(
            scope is null ? AllClaimants : ScopedClaimants,
            new { Method, Version, Source = HatvpMobilityOpinionObservations.Source, scope },
            transaction, cancellationToken: token))).ToArray();
        if (claimants.Length == 0)
            return;

        var candidates = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition("""
            SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
                   decision_observation_id AS DecisionObservationId, reference_id AS ReferenceId,
                   NULL::bigint AS ContradictionObservationId
            FROM knowledge.named_document_citation_candidate
            WHERE claimant_id = ANY(@claimants)
            """, new { claimants }, transaction, cancellationToken: token));
        await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, claimants, candidates.AsList(), token);
    }

    private const string AllClaimants = """
        SELECT claimant_id FROM knowledge.named_document_citation_candidate
        UNION
        SELECT claimant_id FROM knowledge.identity_candidate
        WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        """;

    private const string ScopedClaimants = """
        SELECT claimant_id FROM knowledge.named_document_citation_candidate
        WHERE canonical_scope = @scope OR alias_scope = @scope
        UNION
        SELECT candidate.claimant_id
        FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.observation AS cited ON cited.id = candidate.claim_observation_id
        JOIN ingestion.observation AS citing ON citing.id = candidate.decision_observation_id
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
          AND EXISTS (
              SELECT FROM ingestion.batch AS batch
              WHERE (batch.source, batch.publication_scope) = (@Source, @scope)
                AND batch.id IN (cited.batch_id, citing.batch_id)
          )
        """;
}
