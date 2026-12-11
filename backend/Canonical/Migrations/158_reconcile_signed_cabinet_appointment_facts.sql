-- The dated nominal evaluator has already matched the name, role and cabinet.
-- For fact reconciliation, keep only the independent, exact signed nominations
-- with no forward competition or chained nominal claims.
CREATE VIEW knowledge.signed_cabinet_appointment_candidate AS
SELECT candidate.claim_observation_id, candidate.decision_observation_id,
       candidate.claimant_id, candidate.subject_id, candidate.state, candidate.method, candidate.rule_version,
       claim.normalized_name, appointment.effective_on
FROM knowledge.identity_candidate AS candidate
JOIN knowledge.dated_appointment_claim AS claim
  ON (claim.observation_id, claim.claimant_id) = (candidate.claim_observation_id, candidate.claimant_id)
JOIN ingestion.position_observation AS position ON position.observation_id = claim.observation_id
JOIN ingestion.batch AS opinion ON opinion.id = position.batch_id AND opinion.source = claim.source
JOIN ingestion.nominal_decision_observation AS appointment ON appointment.observation_id = candidate.decision_observation_id
JOIN ingestion.batch AS gazette ON gazette.id = appointment.batch_id AND gazette.source = 'jorf'
WHERE (candidate.method, candidate.rule_version) = ('nominal_document', 2)
  AND candidate.state IN ('confirmed', 'ambiguous') AND candidate.reference_id = ''
  AND candidate.contradiction_observation_id IS NULL
  AND candidate.competition_scope = to_char(claim.starts_on, 'YYYY-MM-DD')
  AND claim.source = 'hatvp-mobility-opinions' AND opinion.publication_scope <> ''
  AND position.position_kind = 'ministerial_cabinet' AND position.temporal_status = 'ended'
  AND NOT position.temporal_conflict AND position.effective_from_precision = 'day'
  AND position.effective_to_precision = 'day' AND position.effective_to > claim.starts_on
  AND appointment.decision_kind = 'nomination' AND appointment.cabinet_issuer IS NOT NULL
  AND appointment.signed_on <= appointment.published_on
  AND position.effective_from = claim.starts_on AND appointment.effective_on = claim.starts_on
  AND NOT EXISTS (
      SELECT FROM knowledge.identity_candidate AS other
      WHERE (other.method, other.rule_version) = (candidate.method, candidate.rule_version)
        AND other.state IN ('eligible', 'confirmed', 'ambiguous')
        AND ((other.claimant_id = candidate.claimant_id AND other.subject_id <> candidate.subject_id
              AND (other.competition_scope IS NULL OR other.competition_scope = candidate.competition_scope))
             OR other.claimant_id = candidate.subject_id OR other.subject_id = candidate.claimant_id)
  );

-- Every incoming competitor must independently support this exact act. An
-- ambiguous candidate with a citation, different act or different source in
-- its competition set cannot supply this fact.
CREATE VIEW knowledge.reconcilable_signed_cabinet_appointment AS
SELECT signed.*
FROM knowledge.signed_cabinet_appointment_candidate AS signed
WHERE signed.state = 'confirmed' OR (
    SELECT coalesce(bool_and(peer.claim_observation_id IS NOT NULL), false)
    FROM knowledge.identity_candidate AS incoming
    LEFT JOIN knowledge.signed_cabinet_appointment_candidate AS peer
      ON (peer.claim_observation_id, peer.decision_observation_id, peer.method, peer.rule_version) =
         (incoming.claim_observation_id, incoming.decision_observation_id, incoming.method, incoming.rule_version)
     AND peer.state = 'ambiguous' AND peer.decision_observation_id = signed.decision_observation_id
    WHERE incoming.subject_id = signed.subject_id AND incoming.claimant_id <> signed.claimant_id
      AND (incoming.method, incoming.rule_version) = (signed.method, signed.rule_version)
      AND incoming.state IN ('eligible', 'confirmed', 'ambiguous')
);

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
           position.effective_to_raw, true)::date)
UNION ALL
SELECT signed.claim_observation_id, signed.decision_observation_id,
       'appointment', signed.effective_on, signed.rule_version, signed.method
FROM knowledge.reconcilable_signed_cabinet_appointment AS signed
WHERE signed.state = 'ambiguous';

CREATE OR REPLACE FUNCTION knowledge.project_position_appointment_evidence() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.reconcile_position_appointment_evidence(ARRAY(
        WITH changed AS MATERIALIZED (
            SELECT claim_observation_id, claimant_id, subject_id
            FROM changed_identity_candidates
            WHERE (method, rule_version) = ('nominal_document', 2)
        ), endpoints AS (
            SELECT claimant_id AS id FROM changed
            UNION SELECT subject_id FROM changed
        ), affected AS MATERIALIZED (
            SELECT candidate.claim_observation_id, candidate.subject_id
            FROM endpoints
            JOIN knowledge.identity_candidate AS candidate
              ON endpoints.id IN (candidate.claimant_id, candidate.subject_id)
            WHERE (candidate.method, candidate.rule_version) = ('nominal_document', 2)
              AND candidate.state IN ('eligible', 'confirmed', 'ambiguous')
        )
        SELECT claim_observation_id FROM changed
        UNION SELECT claim_observation_id FROM affected
        UNION
        -- An affected candidate can change its other incoming peers' facts
        -- without changing their identity states.
        SELECT peer.claim_observation_id
        FROM (SELECT DISTINCT subject_id FROM affected) AS subject
        JOIN knowledge.identity_candidate AS peer USING (subject_id)
        WHERE (peer.method, peer.rule_version, peer.state) = ('nominal_document', 2, 'ambiguous')
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER project_position_evidence_on_delete AFTER DELETE ON knowledge.identity_candidate
REFERENCING OLD TABLE AS changed_identity_candidates
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.project_position_appointment_evidence();

SELECT knowledge.reconcile_position_appointment_evidence(ARRAY(
    SELECT DISTINCT claim_observation_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('nominal_document', 2, 'ambiguous')
));

CREATE FUNCTION read_model.signed_cabinet_appointment_proof_is_current(
    position_id bigint, appointment_id bigint, claimant uuid, subject uuid, claimant_name text, starts_on date)
RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN EXISTS (
        SELECT
        FROM read_model.projected_position AS assignment
        JOIN ingestion.position_observation AS position ON position.observation_id = assignment.observation_id
        JOIN read_model.position_documentary_names AS names ON names.observation_id = assignment.observation_id
        JOIN ingestion.public_observation_by_id(position_id) AS opinion ON opinion.batch_id = position.batch_id
        JOIN LATERAL (
            SELECT published_on
            FROM read_model.nominal_decision AS decision
            WHERE (decision.observation_id, decision.subject_id, decision.normalized_name, decision.effective_on) =
                  (appointment_id, subject, claimant_name, starts_on)
              AND decision.source = 'jorf' AND decision.decision_kind = 'nomination'
            LIMIT 1
        ) AS decision ON true
        JOIN ingestion.public_observation_by_id(appointment_id) AS gazette ON gazette.assertion_kind = 'official_decision'
        WHERE (assignment.observation_id, assignment.person_id, assignment.source) =
              (position_id, claimant, 'hatvp-mobility-opinions')
          AND names.normalized_name = claimant_name
          AND opinion.assertion_kind = 'official_record' AND position.effective_to <= opinion.observed_on
          AND decision.published_on <= opinion.observed_on
          AND read_model.position_source_proofs_are_public(assignment, 'ministerial_cabinet')
          AND read_model.search_identity_is_current(subject)
          AND EXISTS (
              SELECT FROM read_model.identity_document_proof AS proof
              WHERE (proof.entity_id, proof.kind, proof.source) = (subject, 'person', 'jorf')
          )
          AND EXISTS (
              SELECT FROM read_model.cabinet_appointment_issuer AS issuer WHERE issuer.observation_id = appointment_id
          )
    ) AND NOT read_model.documentary_exclusion_applies(claimant, subject, '{}');
END;
$$;

-- This lookup can support another documentary fact while resolving the graph.
-- Its exclusion check uses independent documentary links and skips cabinet links.
CREATE FUNCTION read_model.signed_cabinet_appointment_fact_at(position_id bigint)
RETURNS TABLE (kind text, effective_on date, supporting_observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY
    SELECT evidence.kind, evidence.effective_on, evidence.supporting_observation_id
    FROM knowledge.position_fact_evidence AS evidence
    JOIN knowledge.reconcilable_signed_cabinet_appointment AS signed
      ON (signed.claim_observation_id, signed.decision_observation_id, signed.rule_version, signed.method, signed.effective_on) =
         (evidence.position_observation_id, evidence.supporting_observation_id,
          evidence.identity_rule_version, evidence.identity_method, evidence.effective_on)
    WHERE evidence.position_observation_id = position_id AND evidence.kind = 'appointment'
      AND read_model.signed_cabinet_appointment_proof_is_current(signed.claim_observation_id,
          signed.decision_observation_id, signed.claimant_id, signed.subject_id, signed.normalized_name, signed.effective_on)
      AND (signed.state = 'confirmed' OR NOT EXISTS (
          SELECT
          FROM knowledge.signed_cabinet_appointment_candidate AS peer
          WHERE peer.subject_id = signed.subject_id AND peer.claimant_id <> signed.claimant_id
            AND peer.decision_observation_id = signed.decision_observation_id
            AND NOT read_model.signed_cabinet_appointment_proof_is_current(peer.claim_observation_id,
                peer.decision_observation_id, peer.claimant_id, peer.subject_id, peer.normalized_name, peer.effective_on)
      ));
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
      )
    UNION ALL
    SELECT signed.kind, signed.effective_on, signed.supporting_observation_id
    FROM read_model.signed_cabinet_appointment_fact_at(position_id) AS signed
    JOIN knowledge.identity_candidate AS candidate
      ON (candidate.claim_observation_id, candidate.decision_observation_id) = (position_id, signed.supporting_observation_id)
     AND (candidate.method, candidate.rule_version, candidate.state) = ('nominal_document', 2, 'ambiguous')
    WHERE NOT read_model.identity_link_excluded(candidate.claimant_id, candidate.subject_id);
END;
$$;
