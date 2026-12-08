using Dapper;
using Demotrack.Canonical.Messaging;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class OfficialPositionAffiliationRule
{
    private const string Method = IdentityResolution.OfficialPositionAffiliation;
    private const int Version = 1;

    public static async Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, CancellationToken token)
    {
        var edition = new { Method, Version, message.ImportId, message.Source, scope };
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasAffiliationPositions, edition,
            transaction, cancellationToken: token)))
        {
            await RefreshAsync(connection, transaction, ChangedEdition, edition, token);
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM knowledge.official_affiliation_recheck",
                transaction: transaction, cancellationToken: token));
        }
    }

    public static Task RefreshWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token) => RefreshAsync(connection, transaction, MissingProof, new { Method, Version, source }, token);

    public static Task RefreshCompetingLinksAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid[] aliases,
        CancellationToken token) => aliases.Length > 0
        ? RefreshAsync(connection, transaction, ChangedCompetingLinks, new { Method, Version, aliases }, token)
        : Task.CompletedTask;

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string affectedQuery,
        object affectedParameters, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        var claimants = (await connection.QueryAsync<Guid>(new CommandDefinition(affectedQuery,
            affectedParameters, transaction, cancellationToken: token))).ToArray();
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

    private const string EditionLinks = """
        SELECT candidate.claimant_id FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.position_observation AS reference ON reference.observation_id = candidate.claim_observation_id
        JOIN ingestion.position_observation AS mention ON mention.observation_id = candidate.decision_observation_id
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
          AND EXISTS (
              SELECT FROM ingestion.batch AS batch
              WHERE (batch.source, batch.publication_scope) = (@Source, @scope)
                AND batch.id IN (reference.batch_id, mention.batch_id)
          )
        """;

    private const string HasAffiliationPositions = """
        SELECT EXISTS (
            SELECT FROM ingestion.position_observation
            WHERE batch_id = @ImportId AND affiliation_identity_role IS NOT NULL
        ) OR EXISTS (
            SELECT FROM knowledge.official_affiliation_recheck
        ) OR EXISTS (
        """ + EditionLinks + ")";

    private const string ChangedEdition = """
        WITH edition AS MATERIALIZED (
            SELECT person_id, affiliation_identity_role FROM knowledge.official_public_position_input
            WHERE batch_id = @ImportId
        ), new_reference_people AS (
            SELECT array_agg(DISTINCT person_id) AS people FROM edition WHERE affiliation_identity_role = 'reference'
            HAVING count(*) > 0
        ), new_mentions AS (
            SELECT array_agg(DISTINCT person_id) AS people FROM edition WHERE affiliation_identity_role = 'mention'
            HAVING count(*) > 0
        )
        SELECT DISTINCT candidate.claimant_id FROM new_reference_people AS reference
        CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(NULL, reference.people) AS candidate
        UNION
        SELECT candidate.claimant_id FROM new_mentions AS mention
        CROSS JOIN LATERAL knowledge.official_position_affiliation_candidates(@scope, NULL, mention.people) AS candidate
        UNION
        SELECT claimant_id FROM knowledge.official_affiliation_recheck
        UNION
        """ + "\n" + EditionLinks;

    private const string MissingProof = """
        SELECT DISTINCT candidate.claimant_id FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.position_observation AS reference ON reference.observation_id = candidate.claim_observation_id
        JOIN ingestion.position_observation AS mention ON mention.observation_id = candidate.decision_observation_id
        WHERE (candidate.method, candidate.rule_version) = (@Method, @Version) AND candidate.state <> 'superseded'
          AND EXISTS (SELECT FROM ingestion.batch AS batch WHERE batch.source = @source AND batch.id IN (reference.batch_id, mention.batch_id))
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
