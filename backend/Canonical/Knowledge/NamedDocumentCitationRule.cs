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
                RefreshAsync(connection, transaction, [scope], token, visibilityChanged: true),
            HatvpMobilityOpinionObservations.Source or EthicsConnector.Source =>
                RefreshAsync(connection, transaction, null, token, visibilityChanged: true),
            _ => Task.CompletedTask
        };

    public static async Task<string[]?> RefreshWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, string scope, string key, CancellationToken token)
    {
        if (source is not (HatvpMobilityOpinionObservations.Source or EthicsConnector.Source))
            return null;

        var scopes = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT scope FROM knowledge.mobility_opinion_withdrawal_scopes(@source, @scope, @key)
            """, new { source, scope, key }, transaction, cancellationToken: token))).ToArray();
        await RefreshAsync(connection, transaction, scopes, token, visibilityChanged: true);
        return scopes;
    }

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[]? scopes, CancellationToken token, bool visibilityChanged = false)
    {
        if (scopes is { Length: 0 })
            return;

        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock,
            transaction: transaction, cancellationToken: token));
        var claimants = (await connection.QueryAsync<Guid>(new CommandDefinition(
            scopes is null ? AllClaimants : ScopedClaimants,
            new { Method, Version, Source = HatvpMobilityOpinionObservations.Source, scopes },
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
        var changed = await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, claimants, candidates.AsList(), token);
        if (visibilityChanged)
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT knowledge.queue_dated_positions_for_people(ARRAY(
                    SELECT DISTINCT endpoint.id FROM knowledge.identity_candidate AS link
                    CROSS JOIN LATERAL (VALUES (link.claimant_id), (link.subject_id)) AS endpoint(id)
                    WHERE (link.method, link.rule_version) = (@Method, @Version)
                      AND link.claimant_id = ANY(@claimants) AND link.state = 'confirmed'
                ), true) WHERE current_setting('demotrack.qualification_regional_index', true) = 'on';
                """, new { Method, Version, claimants }, transaction, cancellationToken: token));
        if (changed || visibilityChanged)
            await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token, regionalOnly: true);
    }

    private const string AllClaimants = """
        SELECT claimant_id FROM knowledge.named_document_citation_candidate
        UNION
        SELECT claimant_id FROM knowledge.identity_candidate
        WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        """;

    private const string ScopedClaimants = """
        SELECT claimant_id FROM knowledge.named_document_citation_candidate
        WHERE canonical_scope = ANY(@scopes) OR alias_scope = ANY(@scopes)
        UNION
        SELECT candidate.claimant_id
        FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.observation AS cited ON cited.id = candidate.claim_observation_id
        JOIN ingestion.observation AS citing ON citing.id = candidate.decision_observation_id
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
          AND EXISTS (
              SELECT FROM ingestion.batch AS batch
              WHERE batch.source = @Source AND batch.publication_scope = ANY(@scopes)
                AND batch.id IN (cited.batch_id, citing.batch_id)
          )
        """;
}
