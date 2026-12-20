using System.Text.Json;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.DocumentCitations;

namespace Demotrack.Canonical.Knowledge;

internal sealed class CitationRepository(NpgsqlConnection connection, NpgsqlTransaction transaction,
    long[] affected, CancellationToken token)
{
    private CommandDefinition Command(string sql, object parameters) =>
        new(sql, parameters, transaction, cancellationToken: token);

    internal async Task<List<Candidate>> CandidatesAsync() =>
        (await connection.QueryAsync<Candidate>(Command(CurrentProofs, new { affected }))).AsList();

    internal async Task<HashSet<Proof>> ConfirmedAsync() =>
        (await connection.QueryAsync<Proof>(Command(ConfirmedProofs, new { affected }))).ToHashSet();

    internal async Task<HashSet<(Guid Root, Guid Alias)>> AnchorsAsync(Guid[] ids) =>
        ids.Length == 0 ? [] : (await connection.QueryAsync<(Guid, Guid)>(Command(Anchors, new { ids }))).ToHashSet();

    internal Task SaveAsync(IEnumerable<(Proof Proof, string State)> current, string operation, bool rebuilding)
    {
        var decisions = JsonSerializer.Serialize(current.Select(item => new
        {
            claimant_id = item.Proof.ClaimantId,
            subject_id = item.Proof.SubjectId,
            claim_observation_id = item.Proof.ClaimObservationId,
            decision_observation_id = item.Proof.DecisionObservationId,
            reference_id = item.Proof.ReferenceId,
            state = item.State
        }));
        return connection.ExecuteAsync(Command(StoreDecisions, new { affected, decisions, operation, rebuilding }));
    }

    private const string CurrentProofs = """
        WITH blocks AS MATERIALIZED (
            SELECT act_id, role, array_agg(DISTINCT entity_id) AS holders
            FROM knowledge.named_act_holder WHERE observation_id = ANY(@affected) GROUP BY act_id, role
        )
        SELECT proof.claim_observation_id AS "ClaimObservationId", proof.decision_observation_id AS "DecisionObservationId",
               proof.reference_id AS "ReferenceId", earlier.holders AS "EarlierHolders", later.holders AS "LaterHolders"
        FROM knowledge.named_document_citation_candidate proof
        JOIN ingestion.named_act claim ON claim.observation_id = proof.claim_observation_id
        JOIN ingestion.named_act decision ON decision.observation_id = proof.decision_observation_id
        JOIN blocks earlier ON (earlier.act_id, earlier.role) = (claim.act_id, claim.role)
        JOIN blocks later ON (later.act_id, later.role) = (decision.act_id, decision.role)
        WHERE proof.claim_observation_id = ANY(@affected) AND proof.decision_observation_id = ANY(@affected)
        """;

    private const string ConfirmedProofs = """
        SELECT claimant_id AS "ClaimantId", subject_id AS "SubjectId",
               claim_observation_id AS "ClaimObservationId", decision_observation_id AS "DecisionObservationId",
               reference_id AS "ReferenceId"
        FROM knowledge.identity_candidate
        WHERE (method, rule_version, state) = ('named_document_citation', 1, 'confirmed')
          AND (claim_observation_id = ANY(@affected) OR decision_observation_id = ANY(@affected))
        """;

    private const string Anchors = """
        SELECT canonical_id, alias_id FROM read_model.named_act_independent_anchor
        WHERE canonical_id = ANY(@ids) OR alias_id = ANY(@ids)
        """;

    private const string StoreDecisions = """
        WITH evaluated AS MATERIALIZED (
            SELECT * FROM jsonb_to_recordset(@decisions::jsonb) AS proof(
                claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
                reference_id text, state text)
        ), previous AS MATERIALIZED (
            SELECT * FROM knowledge.identity_candidate WHERE method = 'named_document_citation' AND rule_version = 1
              AND (claim_observation_id = ANY(@affected) OR decision_observation_id = ANY(@affected))
        ), retired AS (
            UPDATE knowledge.identity_candidate old SET state = 'superseded', evaluated_at = clock_timestamp()
            WHERE old.method = 'named_document_citation' AND old.rule_version = 1 AND old.state <> 'superseded'
              AND (old.claim_observation_id = ANY(@affected) OR old.decision_observation_id = ANY(@affected))
              AND (NOT @rebuilding OR old.state = 'confirmed')
              AND NOT EXISTS (SELECT FROM evaluated WHERE (claim_observation_id, decision_observation_id) =
                  (old.claim_observation_id, old.decision_observation_id))
            RETURNING old.claim_observation_id, old.decision_observation_id, old.state
        ), accepted AS (
            INSERT INTO knowledge.identity_candidate AS link (claim_observation_id, decision_observation_id,
                claimant_id, subject_id, reference_id, rule_version, method, state)
            SELECT claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
                   1, 'named_document_citation', state FROM evaluated
            ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
            DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id,
                          claimant_id = EXCLUDED.claimant_id, subject_id = EXCLUDED.subject_id,
                          evaluated_at = clock_timestamp()
            WHERE (link.state, link.reference_id, link.claimant_id, link.subject_id) IS DISTINCT FROM
                  (EXCLUDED.state, EXCLUDED.reference_id, EXCLUDED.claimant_id, EXCLUDED.subject_id)
            RETURNING link.claim_observation_id, link.decision_observation_id, link.state
        )
        INSERT INTO knowledge.identity_resolution_transition
            (claim_observation_id, decision_observation_id, method, rule_version, previous_state, current_state, origin)
        SELECT proof.claim_observation_id, proof.decision_observation_id, 'named_document_citation', 1,
               previous.state, proof.state, @operation
        FROM (SELECT * FROM accepted UNION ALL SELECT * FROM retired) proof
        LEFT JOIN previous USING (claim_observation_id, decision_observation_id);

        SELECT knowledge.refresh_citation_members(@affected);
        """;
}
