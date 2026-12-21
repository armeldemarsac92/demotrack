using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class AppointmentRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Claim(Guid Claimant, long? Observation, string? Office, bool Dated, bool Cited, bool Available,
        bool HasUnmappedMention);
    internal sealed record Decision(long Observation, string State, bool Supported);
    internal sealed record Result(Guid Claimant, long? Observation, string Basis, string Outcome);

    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal Task<IEnumerable<Claim>> ReadAsync(Guid[] claimants) =>
        db.QueryAsync<Claim>(Command(FindInputs, new { claimants }));

    internal Task<IEnumerable<Decision>> DecisionsAsync(long[] observations, bool dated) =>
        db.QueryAsync<Decision>(Command(dated ? IndependentDecisions : DocumentedDecisions, new { observations }));

    internal Task SaveAsync(Result[] reviews) => db.ExecuteAsync(Command("""
        INSERT INTO knowledge.appointment_evidence_review (claimant_id, claim_observation_id, basis, outcome)
        SELECT * FROM unnest(@owners, @observations::bigint[], @basis, @outcomes)
        """, new
    {
        owners = reviews.Select(r => r.Claimant).ToArray(),
        observations = reviews.Select(r => r.Observation).ToArray(),
        basis = reviews.Select(r => r.Basis).ToArray(),
        outcomes = reviews.Select(r => r.Outcome).ToArray()
    }));

    private const string FindInputs = """
        WITH requested AS MATERIALIZED (
            SELECT * FROM unnest(@claimants::uuid[]) input(claimant_id)
        ), claims AS MATERIALIZED (
            SELECT request.claimant_id, claim.observation_id, proof.office,
                   evidence.refs, evidence.normalized_name, evidence.starts_on
            FROM requested request
            LEFT JOIN knowledge.appointment_review_input claim USING (claimant_id)
            LEFT JOIN ingestion.assignment_proof proof USING (observation_id)
            LEFT JOIN LATERAL (
                SELECT CASE WHEN registered.reference_id IS NOT NULL THEN ARRAY[registered.reference_id] END AS refs,
                       registered.normalized_name, registered.starts_on
                FROM knowledge.registered_appointment_claim registered
                WHERE (registered.claimant_id, registered.observation_id) = (request.claimant_id, claim.observation_id)
                UNION ALL
                SELECT proof.refs, holder.normalized_name, NULL::date
                FROM ingestion.position_observation role
                LEFT JOIN LATERAL (
                    SELECT name.normalized_name FROM ingestion.person_observation name
                    WHERE (name.batch_id, name.source_entity_id) = (role.batch_id, role.person_key)
                      AND read_model.observation_is_published(name.observation_id)
                    LIMIT 1
                ) holder ON true
                WHERE role.observation_id = proof.observation_id
            ) evidence ON true
        )
        SELECT c.claimant_id AS "Claimant", c.observation_id AS "Observation",
               c.office AS "Office", c.starts_on IS NOT NULL AS "Dated",
               c.refs IS NOT NULL AS "Cited",
               p.observation_id IS NOT NULL AS "Available",
               CASE WHEN p.observation_id IS NOT NULL AND c.refs IS NOT NULL AND c.normalized_name <> '' THEN EXISTS (
                    SELECT FROM unnest(c.refs) cited(reference_id)
                    CROSS JOIN LATERAL (
                        SELECT d.observation_id, d.batch_id, d.person_key
                        FROM knowledge.appointment_reference reference
                        JOIN ingestion.nominal_decision_observation d USING (observation_id)
                        WHERE reference.reference_id = cited.reference_id AND d.decision_kind = 'nomination'
                          AND (c.office IS NULL OR NOT EXISTS (
                              SELECT FROM ingestion.assignment_proof typed WHERE typed.observation_id = d.observation_id))
                        OFFSET 0
                    ) d
                    CROSS JOIN LATERAL (
                        SELECT observation_id FROM ingestion.person_observation name
                        WHERE (name.batch_id, name.source_entity_id) = (d.batch_id, d.person_key)
                          AND name.normalized_name = c.normalized_name
                        LIMIT 1
                    ) subject
                    WHERE read_model.observation_is_published(d.observation_id)
                      AND read_model.observation_is_published(subject.observation_id)
                      AND EXISTS (SELECT FROM read_model.nominal_decision current
                                  WHERE current.observation_id = d.observation_id OFFSET 0)
               ) ELSE false END AS "HasUnmappedMention"
        FROM claims c
        LEFT JOIN LATERAL (
            SELECT role.observation_id FROM read_model.position role
            WHERE (role.observation_id, role.person_id) = (c.observation_id, c.claimant_id)
              AND read_model.observation_is_published(role.observation_id)
            LIMIT 1
        ) p ON true
        """;

    private const string DocumentedDecisions = """
        SELECT candidate.claim_observation_id AS "Observation", candidate.state AS "State",
               EXISTS (SELECT FROM read_model.cited_assignment link
                       WHERE (link.claim_observation_id, link.decision_observation_id) =
                             (candidate.claim_observation_id, candidate.decision_observation_id)
                         AND (link.canonical_id, link.alias_id, link.rule_version) =
                             (candidate.claimant_id, candidate.subject_id, candidate.rule_version)) AS "Supported"
        FROM knowledge.identity_candidate candidate
        WHERE candidate.claim_observation_id = ANY(@observations)
          AND candidate.method = 'nominal_document' AND candidate.rule_version = 3
          AND candidate.state <> 'superseded'
        """;

    private const string IndependentDecisions = """
        SELECT candidate.claim_observation_id AS "Observation", candidate.state AS "State",
               EXISTS (SELECT FROM knowledge.registered_appointment_proof link
                       WHERE (link.claim_observation_id, link.decision_observation_id) =
                             (candidate.claim_observation_id, candidate.decision_observation_id))
               AND NOT read_model.identity_link_excluded(candidate.claimant_id, candidate.subject_id) AS "Supported"
        FROM knowledge.identity_candidate candidate
        WHERE candidate.claim_observation_id = ANY(@observations)
          AND candidate.method = 'nominal_document' AND candidate.rule_version = 2
          AND candidate.state <> 'superseded'
        """;
}
