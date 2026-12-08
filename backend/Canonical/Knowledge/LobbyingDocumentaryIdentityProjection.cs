using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class LobbyingDocumentaryIdentityProjection
{
    private const string Method = IdentityResolution.DocumentedLobbyingCareer;
    private const int Version = 1;

    public static bool UsesSource(string? source) => source is
        LobbyingConnector.Source or HistoricalManualSources.DocumentedTransitions or JorfConnector.Source
        or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or AssembleeVotes.Source
        or DilaConnector.Source or HatvpConnector.Source or SenatConnector.Source or SenatVotes.Source;

    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token,
        bool rebuild = false)
    {
        var parameters = new { Method, Version };
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + StageProofs,
            parameters, transaction, cancellationToken: token));
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadAffected,
            parameters, transaction, cancellationToken: token))).ToArray();
        if (affected.Length > 0)
        {
            using var evaluated = await connection.QueryMultipleAsync(new CommandDefinition(ReadCandidates,
                new { affected }, transaction, cancellationToken: token));
            var candidates = (await evaluated.ReadAsync<EvaluatedIdentityCandidate>()).AsList();
            var proofEvaluations = (await evaluated.ReadAsync<(long ClaimId, long DecisionId, bool Changed, string? CompetitionScope)>())
                .ToDictionary(row => (row.ClaimId, row.DecisionId), row => new IdentityProofEvaluation(row.Changed, row.CompetitionScope));
            await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, candidates, token, proofEvaluations);
            await connection.ExecuteAsync(new CommandDefinition(RecordProofs + ProjectProofs,
                parameters, transaction, cancellationToken: token));
        }

        if (rebuild)
            await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.repair_graph_documentary_position_pairs()",
                transaction: transaction, cancellationToken: token));
    }

    private const string StageProofs = """
        CREATE TEMP TABLE lobbying_documentary_evidence ON COMMIT DROP AS
        SELECT proof.evidence AS proof, proof.canonical_id, proof.alias_id,
               proof.canonical_observation_id, proof.alias_observation_id, proof.siren, proof.competition_scope,
               archive.transition_id IS NOT NULL AND archive.proof <> proof.evidence AS proof_changed
        FROM knowledge.lobbying_documented_candidate AS proof
        LEFT JOIN LATERAL (
            SELECT event.id
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
                  (proof.canonical_observation_id, proof.alias_observation_id, @Method, @Version)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition ON true
        LEFT JOIN knowledge.lobbying_documented_decision_evidence AS archive ON archive.transition_id = transition.id;
        """;

    private const string ReadAffected = """
        WITH active AS MATERIALIZED (
            SELECT claimant_id, claim_observation_id, decision_observation_id, state
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        )
        SELECT staged.canonical_id FROM lobbying_documentary_evidence AS staged
        LEFT JOIN active AS decision ON (decision.claim_observation_id, decision.decision_observation_id) =
            (staged.canonical_observation_id, staged.alias_observation_id)
        WHERE decision.claimant_id IS NULL OR staged.proof_changed OR (decision.state = 'confirmed' AND NOT EXISTS (
            SELECT FROM knowledge.lobbying_documented_identity_link AS link
            WHERE (link.canonical_id, link.alias_id) = (staged.canonical_id, staged.alias_id) AND link = staged.proof
        ))
        UNION
        SELECT decision.claimant_id FROM active AS decision
        WHERE NOT EXISTS (
            SELECT FROM lobbying_documentary_evidence AS staged
            WHERE (staged.canonical_observation_id, staged.alias_observation_id) =
                  (decision.claim_observation_id, decision.decision_observation_id)
        );
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, 'siren:' || siren AS ReferenceId,
               NULL::bigint AS ContradictionObservationId
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);

        SELECT canonical_observation_id, alias_observation_id, proof_changed, competition_scope
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);
        """;

    private const string RecordProofs = """
        INSERT INTO knowledge.lobbying_documented_decision_evidence (transition_id, proof)
        SELECT transition.id, staged.proof
        FROM lobbying_documentary_evidence AS staged
        CROSS JOIN LATERAL (
            SELECT event.id, event.current_state
            FROM knowledge.identity_resolution_transition AS event
            WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
                  (staged.canonical_observation_id, staged.alias_observation_id, @Method, @Version)
            ORDER BY event.id DESC LIMIT 1
        ) AS transition
        WHERE transition.current_state IN ('confirmed', 'ambiguous')
        ON CONFLICT DO NOTHING;
        """;

    private const string ProjectProofs = """
        CREATE TEMP TABLE lobbying_documentary_confirmed ON COMMIT DROP AS
        SELECT staged.proof, staged.canonical_id, staged.alias_id
        FROM lobbying_documentary_evidence AS staged
        JOIN knowledge.identity_candidate AS decision
            ON (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) =
               (staged.canonical_observation_id, staged.alias_observation_id, staged.canonical_id, staged.alias_id)
        WHERE (decision.method, decision.rule_version) = (@Method, @Version) AND decision.state = 'confirmed';

        -- Documentary graph pairs follow the deletion and insertion of changed proof rows.
        DELETE FROM knowledge.lobbying_documented_identity_link AS published
        WHERE NOT EXISTS (
            SELECT FROM lobbying_documentary_confirmed AS staged
            WHERE (staged.canonical_id, staged.alias_id) = (published.canonical_id, published.alias_id)
              AND staged.proof = published
        );

        INSERT INTO knowledge.lobbying_documented_identity_link
        SELECT (proof).* FROM lobbying_documentary_confirmed
        ON CONFLICT (canonical_id, alias_id) DO NOTHING;
        """;
}
