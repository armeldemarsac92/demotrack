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
        var evaluated = (await connection.QueryAsync<Citation>(new CommandDefinition(EvaluateClaimants,
            new { Method, Version, Source = HatvpMobilityOpinionObservations.Source, AllScopes = scopes is null, scopes = scopes ?? [] },
            transaction, cancellationToken: token))).AsList();
        if (evaluated.Count == 0)
            return;

        var claimants = evaluated.Select(row => row.ClaimantId).Distinct().ToArray();
        var candidates = new List<EvaluatedIdentityCandidate>();
        foreach (var row in evaluated)
        {
            if (row.SubjectId is { } subject && row.ClaimObservationId is { } claim &&
                row.DecisionObservationId is { } decision && row.ReferenceId is { } reference)
                candidates.Add(new EvaluatedIdentityCandidate(row.ClaimantId, subject, claim, decision, reference));
        }
        var changed = await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, claimants, candidates, token);
        if (visibilityChanged)
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT knowledge.queue_dated_positions_for_people(ARRAY(
                    SELECT DISTINCT endpoint.id FROM knowledge.identity_candidate AS link
                    CROSS JOIN LATERAL (VALUES (link.claimant_id), (link.subject_id)) AS endpoint(id)
                    WHERE (link.method, link.rule_version) = (@Method, @Version)
                      AND link.claimant_id = ANY(@claimants) AND link.state = 'confirmed'
                ), true);
                """, new { Method, Version, claimants }, transaction, cancellationToken: token));
        if (changed || visibilityChanged)
            await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token, regionalOnly: true);
    }

    private sealed record Citation(Guid ClaimantId, Guid? SubjectId, long? ClaimObservationId, long? DecisionObservationId, string? ReferenceId);

    private const string EvaluateClaimants = """
        WITH evaluated AS MATERIALIZED (
            SELECT * FROM knowledge.named_document_citation_candidate
        ), affected AS (
            SELECT claimant_id FROM evaluated
            WHERE @AllScopes OR canonical_scope = ANY(@scopes) OR alias_scope = ANY(@scopes)
            UNION
            SELECT candidate.claimant_id FROM knowledge.identity_candidate AS candidate
            WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
              AND (@AllScopes OR EXISTS (
                  SELECT FROM ingestion.observation AS cited
                  JOIN ingestion.observation AS citing ON citing.id = candidate.decision_observation_id
                  JOIN ingestion.batch AS batch ON batch.id IN (cited.batch_id, citing.batch_id)
                  WHERE cited.id = candidate.claim_observation_id
                    AND batch.source = @Source AND batch.publication_scope = ANY(@scopes)
              ))
        )
        -- Reevaluate all candidates for each affected claimant and retain claimants whose last proof disappeared.
        SELECT affected.claimant_id AS ClaimantId, evaluated.subject_id AS SubjectId,
               evaluated.claim_observation_id AS ClaimObservationId, evaluated.decision_observation_id AS DecisionObservationId,
               evaluated.reference_id AS ReferenceId
        FROM affected LEFT JOIN evaluated USING (claimant_id)
        """;
}
