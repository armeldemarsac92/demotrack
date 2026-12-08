CREATE OR REPLACE VIEW knowledge.position_appointment_evidence_candidate AS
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
  AND (position.effective_from IS NULL OR appointment.effective_on BETWEEN position.effective_from AND
       read_model.career_date_boundary(position.effective_from, position.effective_from_precision,
           position.effective_from_raw, true)::date)
  AND (position.effective_to IS NULL OR appointment.effective_on <=
       read_model.career_date_boundary(position.effective_to, position.effective_to_precision,
           position.effective_to_raw, true)::date);

CREATE FUNCTION knowledge.reconcile_position_appointment_evidence(position_ids bigint[]) RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF cardinality(position_ids) = 0 THEN
        RETURN;
    END IF;

    DELETE FROM knowledge.position_fact_evidence AS actual
    WHERE actual.position_observation_id = ANY(position_ids) AND actual.kind = 'appointment'
      AND NOT EXISTS (
          SELECT FROM knowledge.position_appointment_evidence_candidate AS expected
          WHERE (expected.position_observation_id, expected.supporting_observation_id) =
                (actual.position_observation_id, actual.supporting_observation_id)
      );

    INSERT INTO knowledge.position_fact_evidence AS actual
    SELECT supported.*
    FROM knowledge.position_appointment_evidence_candidate AS supported
    WHERE supported.position_observation_id = ANY(position_ids)
    ON CONFLICT (position_observation_id, supporting_observation_id, kind) DO UPDATE
    SET effective_on = EXCLUDED.effective_on,
        identity_rule_version = EXCLUDED.identity_rule_version, identity_method = EXCLUDED.identity_method
    WHERE (actual.effective_on, actual.identity_rule_version, actual.identity_method) IS DISTINCT FROM
          (EXCLUDED.effective_on, EXCLUDED.identity_rule_version, EXCLUDED.identity_method);
END;
$$;

SELECT knowledge.reconcile_position_appointment_evidence(ARRAY(
    SELECT position_observation_id FROM knowledge.position_appointment_evidence_candidate
    UNION
    SELECT position_observation_id FROM knowledge.position_fact_evidence
));

CREATE OR REPLACE FUNCTION knowledge.project_position_appointment_evidence() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.reconcile_position_appointment_evidence(ARRAY(
        SELECT DISTINCT decision.claim_observation_id
        FROM changed_identity_candidates AS decision
        WHERE (decision.method, decision.rule_version) = ('nominal_document', 2)
    ));
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.position_fact_evidence_at(position_id bigint)
RETURNS TABLE (kind text, effective_on date, supporting_observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
    SELECT evidence.kind, evidence.effective_on, evidence.supporting_observation_id
    FROM knowledge.position_fact_evidence AS evidence
    WHERE evidence.position_observation_id = position_id AND evidence.kind = 'appointment'
      AND EXISTS (
          SELECT FROM read_model.nominal_identity_link_evidence AS current_proof
          CROSS JOIN LATERAL read_model.resolve_graph_node(current_proof.alias_id) AS subject
          WHERE (current_proof.claim_observation_id, current_proof.decision_observation_id, current_proof.rule_version) =
                (evidence.position_observation_id, evidence.supporting_observation_id, evidence.identity_rule_version)
            AND subject.entity_id = current_proof.canonical_id
            AND NOT read_model.identity_link_excluded(current_proof.canonical_id, current_proof.alias_id)
      );
END;
$$;
