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
}
