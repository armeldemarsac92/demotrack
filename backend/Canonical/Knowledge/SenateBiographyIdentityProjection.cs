using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class SenateBiographyIdentityProjection
{
    private const string Method = "senate_biography_mandates";
    private const int Version = 1;

    public static Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        CancellationToken token) => source is SenatConnector.Source or HistoricalManualSources.Biographies
        ? RefreshAsync(connection, transaction, withdrawal: false, token)
        : Task.CompletedTask;

    public static Task RefreshWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string source,
        string scope, CancellationToken token) => source is SenatConnector.Source or HistoricalManualSources.Biographies
        || source == SenatVotes.Source && scope == "observation"
        ? RefreshAsync(connection, transaction, withdrawal: true, token)
        : Task.CompletedTask;

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, bool withdrawal,
        CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction,
            cancellationToken: token));

        string[]? names = null;
        if (withdrawal)
        {
            names = (await connection.QueryAsync<string>(new CommandDefinition(WithdrawnProofNames,
                new { Method, Version }, transaction, cancellationToken: token))).ToArray();
            if (names.Length == 0)
                return;
        }

        var parameters = new { Method, Version, names };
        await connection.ExecuteAsync(new CommandDefinition(StageProofs, parameters, transaction, cancellationToken: token));
        // A newly accepted edition can hide the candidates while its projection waits for this lock.
        // Leave the previous decisions for that publication to recheck.
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(EditionsAreCurrent,
                transaction: transaction, cancellationToken: token)))
            return;

        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(
            withdrawal ? ReadWithdrawalClaimants : ReadAffected, parameters, transaction, cancellationToken: token))).ToArray();
        if (affected.Length == 0)
            return;

        var candidates = await connection.QueryAsync<EvaluatedIdentityCandidate>(new CommandDefinition(ReadCandidates,
            new { affected }, transaction, cancellationToken: token));
        await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, candidates.AsList(), token);

        await connection.ExecuteAsync(new CommandDefinition(RecordProofs,
            new { Method, Version }, transaction, cancellationToken: token));
    }

    private const string ProofColumns = """
        canonical_id, alias_id, senate_batch_id, biography_batch_id, canonical_observation_id, alias_observation_id,
        senate_organization_observation_id, biography_organization_observation_id, biography_position_observation_id,
        first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids
        """;

    private const string EditionsAreCurrent = """
        SELECT count(*) = 2
        FROM knowledge.source_projection AS projected
        JOIN ingestion.source AS active ON (active.key, active.revision) = (projected.source, projected.revision)
        WHERE projected.source IN ('senat', 'biographies')
        """;

    // Withdrawal removes evidence from the current editions. Include ambiguous decisions so a surviving candidate can win.
    private const string WithdrawnProofNames = """
        SELECT DISTINCT lower(btrim(actor.display_name))
        FROM knowledge.identity_candidate AS decision
        JOIN knowledge.identity_observation AS actor ON actor.observation_id = decision.claim_observation_id
        LEFT JOIN knowledge.senate_biography_current_decision_evidence AS proof
            ON (proof.canonical_observation_id, proof.alias_observation_id) =
               (decision.claim_observation_id, decision.decision_observation_id)
        WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state <> 'superseded'
          AND (proof.transition_id IS NULL OR NOT read_model.senate_biography_proofs_are_public(
              decision.reference_id, proof.mandate_observation_ids || ARRAY[
                  proof.canonical_observation_id, proof.alias_observation_id, proof.senate_organization_observation_id,
                  proof.biography_organization_observation_id, proof.biography_position_observation_id
              ]))
        """;

    private const string StageProofs = """
        CREATE TEMP TABLE senate_biography_evidence ON COMMIT DROP AS
        SELECT proof.*, knowledge.senate_biography_proof_fingerprint(
            senate_batch_id, biography_batch_id, senate_organization_observation_id, biography_organization_observation_id,
            biography_position_observation_id, first_mandate_observation_id, last_mandate_observation_id,
            mandate_observation_ids) AS proof_fingerprint
        FROM read_model.senate_biography_candidates(@names::text[]) AS proof;
        """;

    private const string ReadWithdrawalClaimants = """
        SELECT canonical_id FROM senate_biography_evidence
        UNION
        SELECT decision.claimant_id FROM knowledge.identity_candidate AS decision
        JOIN knowledge.identity_observation AS actor ON actor.observation_id = decision.claim_observation_id
        WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state <> 'superseded'
          AND lower(btrim(actor.display_name)) = ANY(@names)
        """;

    private static readonly string ReadAffected = $"""
        WITH active AS MATERIALIZED (
            SELECT claimant_id, claim_observation_id, decision_observation_id, state
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        ), expected AS (
            SELECT {ProofColumns} FROM senate_biography_evidence AS proof
            JOIN active AS decision
                ON (decision.claim_observation_id, decision.decision_observation_id) =
                   (proof.canonical_observation_id, proof.alias_observation_id)
            WHERE decision.state = 'confirmed'
        ), recorded AS (
            SELECT {ProofColumns} FROM knowledge.senate_biography_current_decision_evidence WHERE state = 'confirmed'
        ), changed AS (
            (SELECT * FROM expected EXCEPT SELECT * FROM recorded)
            UNION
            (SELECT * FROM recorded EXCEPT SELECT * FROM expected)
        )
        SELECT canonical_id FROM changed
        UNION
        SELECT proof.canonical_id FROM senate_biography_evidence AS proof
        WHERE NOT EXISTS (
            SELECT FROM active AS decision
            WHERE (decision.claim_observation_id, decision.decision_observation_id) =
                  (proof.canonical_observation_id, proof.alias_observation_id)
        ) OR knowledge.identity_proof_needs_revision(@Method, @Version,
            proof.canonical_observation_id, proof.alias_observation_id, proof.proof_fingerprint)
        UNION
        SELECT decision.claimant_id FROM active AS decision
        WHERE NOT EXISTS (
              SELECT FROM senate_biography_evidence AS proof
              WHERE (proof.canonical_observation_id, proof.alias_observation_id) =
                    (decision.claim_observation_id, decision.decision_observation_id)
          );
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, actor_key AS ReferenceId,
               NULL::bigint AS ContradictionObservationId, proof_fingerprint AS ProofFingerprint
        FROM senate_biography_evidence
        WHERE canonical_id = ANY(@affected);
        """;

    private const string RecordProofs = """
        INSERT INTO knowledge.senate_biography_decision_evidence (
            transition_id, senate_batch_id, biography_batch_id, canonical_observation_id, alias_observation_id,
            senate_organization_observation_id, biography_organization_observation_id, biography_position_observation_id,
            first_mandate_observation_id, last_mandate_observation_id, mandate_observation_ids)
        SELECT transition.id, proof.senate_batch_id, proof.biography_batch_id,
               proof.canonical_observation_id, proof.alias_observation_id, proof.senate_organization_observation_id,
               proof.biography_organization_observation_id, proof.biography_position_observation_id,
               proof.first_mandate_observation_id, proof.last_mandate_observation_id, proof.mandate_observation_ids
        FROM senate_biography_evidence AS proof
        CROSS JOIN LATERAL (
            SELECT event.id, event.current_state, event.proof_fingerprint
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.rule_version, event.method) =
                  (proof.canonical_observation_id, proof.alias_observation_id, @Version, @Method)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition
        WHERE transition.current_state IN ('confirmed', 'ambiguous')
          AND transition.proof_fingerprint = proof.proof_fingerprint
        ON CONFLICT DO NOTHING;
        """;

}
