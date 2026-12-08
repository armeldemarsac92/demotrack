using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class OfficialPositionAffiliationRule
{
    private const string Method = IdentityResolution.OfficialPositionAffiliation;
    private const int Version = 1;

    public static Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, CancellationToken token) => UsesSource(source)
        ? RefreshAsync(connection, transaction, ChangedEdition, source == DilaConnector.Source ? null : scope, null, token)
        : Task.CompletedTask;

    public static Task RefreshWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token) => UsesSource(source) ? RefreshAsync(connection, transaction, MissingProof, null, null, token) : Task.CompletedTask;

    public static Task RefreshCompetingLinksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] aliases,
        CancellationToken token) => aliases.Length > 0
        ? RefreshAsync(connection, transaction, ChangedCompetingLinks, null, aliases, token)
        : Task.CompletedTask;

    private static bool UsesSource(string source) => source is DilaConnector.Source or AssembleeHearingConnector.Source;

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string affectedQuery,
        string? scope, Guid[]? aliases, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        var claimants = (await connection.QueryAsync<Guid>(new CommandDefinition(affectedQuery,
            new { Method, Version, scope, aliases }, transaction, cancellationToken: token))).ToArray();
        if (claimants.Length == 0)
            return;

        var candidates = (await connection.QueryAsync<Affiliation>(new CommandDefinition("""
            SELECT claimant_id AS ClaimantId, subject_id AS SubjectId, claim_observation_id AS ClaimObservationId,
                   decision_observation_id AS DecisionObservationId, competition_scope AS Scope
            FROM knowledge.official_position_affiliation_candidates(NULL, @claimants) AS candidate
            WHERE NOT knowledge.official_position_has_competing_link(candidate.claimant_id, candidate.subject_id)
            """, new { claimants }, transaction, cancellationToken: token))).AsList();
        var evidence = candidates.ToDictionary(candidate => (candidate.ClaimObservationId, candidate.DecisionObservationId),
            candidate => new IdentityProofEvaluation(false, candidate.Scope));
        await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, claimants,
            candidates.Select(candidate => new EvaluatedIdentityCandidate(candidate.ClaimantId, candidate.SubjectId,
                candidate.ClaimObservationId, candidate.DecisionObservationId, "")).ToArray(), token, evidence);
    }

    private sealed record Affiliation(Guid ClaimantId, Guid SubjectId, long ClaimObservationId, long DecisionObservationId, string Scope);

    private const string ChangedEdition = """
        SELECT DISTINCT claimant_id FROM knowledge.official_position_affiliation_candidates(@scope, NULL)
        UNION
        SELECT claimant_id FROM knowledge.identity_candidate
        WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
          AND (@scope::text IS NULL OR competition_scope = @scope)
        """;

    private const string MissingProof = """
        SELECT DISTINCT candidate.claimant_id FROM knowledge.identity_candidate AS candidate
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
          AND (NOT EXISTS (
                SELECT FROM knowledge.official_public_position_proof AS proof
                WHERE proof.observation_id = candidate.claim_observation_id AND proof.person_id = candidate.claimant_id
            ) OR NOT EXISTS (
                SELECT FROM knowledge.official_public_position_proof AS proof
                WHERE proof.observation_id = candidate.decision_observation_id AND proof.person_id = candidate.subject_id
            ))
        """;

    private const string ChangedCompetingLinks = """
        SELECT claimant_id FROM knowledge.official_position_affiliation_candidates(NULL, NULL, @aliases)
        UNION
        SELECT claimant_id FROM knowledge.identity_candidate
        WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded' AND subject_id = ANY(@aliases)
        """;
}
