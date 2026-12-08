CREATE TABLE knowledge.position_fact_evidence (
    position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    supporting_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    kind text NOT NULL CHECK (kind = 'appointment'),
    effective_on date NOT NULL,
    identity_rule_version integer NOT NULL,
    identity_method text NOT NULL,
    PRIMARY KEY (position_observation_id, supporting_observation_id, kind),
    FOREIGN KEY (position_observation_id, supporting_observation_id, identity_rule_version, identity_method)
        REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method)
        ON DELETE CASCADE
);

-- Identity resolution supplies the named parties. The fact rule requires an appointment
-- with an explicit effective day compatible with the period of the source position.
CREATE VIEW knowledge.position_appointment_evidence_candidate AS
SELECT decision.claim_observation_id AS position_observation_id,
       decision.decision_observation_id AS supporting_observation_id,
       'appointment'::text AS kind, appointment.effective_on,
       decision.rule_version AS identity_rule_version, decision.method AS identity_method
FROM knowledge.identity_candidate AS decision
JOIN ingestion.position_observation AS position ON position.observation_id = decision.claim_observation_id
JOIN ingestion.nominal_decision_observation AS appointment ON appointment.observation_id = decision.decision_observation_id
JOIN ingestion.batch AS position_batch ON position_batch.id = position.batch_id
JOIN ingestion.batch AS appointment_batch ON appointment_batch.id = appointment.batch_id
WHERE (decision.method, decision.rule_version, decision.state) = ('nominal_document', 2, 'confirmed')
  AND decision.contradiction_observation_id IS NULL
  AND position_batch.source <> appointment_batch.source
  AND appointment.decision_kind = 'nomination' AND appointment.effective_on IS NOT NULL
  AND NOT position.temporal_conflict AND position.temporal_status <> 'planned'
  AND (position.effective_from IS NULL OR position.effective_from = appointment.effective_on)
  AND (position.effective_to IS NULL OR appointment.effective_on <= position.effective_to);

CREATE FUNCTION knowledge.project_position_appointment_evidence() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    DELETE FROM knowledge.position_fact_evidence AS evidence
    USING changed_identity_candidates AS decision
    WHERE (evidence.position_observation_id, evidence.supporting_observation_id,
           evidence.identity_rule_version, evidence.identity_method) =
          (decision.claim_observation_id, decision.decision_observation_id, decision.rule_version, decision.method)
      AND evidence.kind = 'appointment'
      AND NOT EXISTS (
          SELECT FROM knowledge.position_appointment_evidence_candidate AS supported
          WHERE (supported.position_observation_id, supported.supporting_observation_id,
                 supported.identity_rule_version, supported.identity_method) =
                (decision.claim_observation_id, decision.decision_observation_id, decision.rule_version, decision.method)
      );

    INSERT INTO knowledge.position_fact_evidence AS evidence
    SELECT supported.*
    FROM changed_identity_candidates AS decision
    JOIN knowledge.position_appointment_evidence_candidate AS supported
      ON (supported.position_observation_id, supported.supporting_observation_id,
          supported.identity_rule_version, supported.identity_method) =
         (decision.claim_observation_id, decision.decision_observation_id, decision.rule_version, decision.method)
    ON CONFLICT (position_observation_id, supporting_observation_id, kind) DO UPDATE
    SET effective_on = EXCLUDED.effective_on,
        identity_rule_version = EXCLUDED.identity_rule_version, identity_method = EXCLUDED.identity_method
    WHERE (evidence.effective_on, evidence.identity_rule_version, evidence.identity_method) IS DISTINCT FROM
          (EXCLUDED.effective_on, EXCLUDED.identity_rule_version, EXCLUDED.identity_method);

    RETURN NULL;
END;
$$;

CREATE TRIGGER project_position_evidence_on_insert AFTER INSERT ON knowledge.identity_candidate
REFERENCING NEW TABLE AS changed_identity_candidates
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.project_position_appointment_evidence();

CREATE TRIGGER project_position_evidence_on_update AFTER UPDATE ON knowledge.identity_candidate
REFERENCING NEW TABLE AS changed_identity_candidates
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.project_position_appointment_evidence();

INSERT INTO knowledge.position_fact_evidence SELECT * FROM knowledge.position_appointment_evidence_candidate;

CREATE FUNCTION read_model.position_fact_evidence_at(position_id bigint)
RETURNS TABLE (kind text, effective_on date, supporting_observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
    SELECT evidence.kind, evidence.effective_on, evidence.supporting_observation_id
    FROM knowledge.position_fact_evidence AS evidence
    WHERE evidence.position_observation_id = position_id AND evidence.kind = 'appointment'
      AND EXISTS (
          SELECT FROM read_model.nominal_identity_link_evidence AS current_proof
          WHERE (current_proof.claim_observation_id, current_proof.decision_observation_id, current_proof.rule_version) =
                (evidence.position_observation_id, evidence.supporting_observation_id, evidence.identity_rule_version)
            AND NOT read_model.identity_link_excluded(current_proof.canonical_id, current_proof.alias_id)
            AND EXISTS (SELECT FROM read_model.identity AS subject WHERE subject.entity_id = current_proof.alias_id)
      );
END;
$$;
