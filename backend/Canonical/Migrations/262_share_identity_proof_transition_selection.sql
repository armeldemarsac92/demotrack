CREATE FUNCTION knowledge.identity_latest_transition(
    method text, version integer, claim bigint, decision bigint
)
RETURNS TABLE (id bigint, current_state text, proof_fingerprint bytea)
LANGUAGE sql STABLE AS $$
    SELECT event.id, event.current_state, event.proof_fingerprint
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.method, event.rule_version, event.claim_observation_id, event.decision_observation_id)
        = ($1, $2, $3, $4)
    ORDER BY event.id DESC
    LIMIT 1;
$$;

CREATE OR REPLACE FUNCTION knowledge.identity_latest_proof_fingerprint(
    method text, version integer, claim bigint, decision bigint
)
RETURNS bytea LANGUAGE sql STABLE STRICT AS $$
    SELECT latest.proof_fingerprint FROM knowledge.identity_latest_transition($1, $2, $3, $4) AS latest;
$$;

-- Check the latest transition before comparing the fingerprint. An older
-- matching transition cannot receive evidence after supersession or revision.
CREATE FUNCTION knowledge.identity_proof_transition(
    method text, version integer, claim bigint, decision bigint, fingerprint bytea
)
RETURNS TABLE (id bigint)
LANGUAGE sql STABLE AS $$
    SELECT latest.id
    FROM knowledge.identity_latest_transition($1, $2, $3, $4) AS latest
    WHERE latest.current_state IN ('confirmed', 'ambiguous') AND latest.proof_fingerprint = $5;
$$;

-- Keep each documentary view's publication conditions and use the same event selection.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE OR REPLACE VIEW knowledge.hatvp_parliament_active_decision_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.state,
       proof.reference_id, proof.canonical_observation_id, proof.alias_observation_id,
       proof.declaration_observation_id, proof.xml_document_id, proof.index_document_id
FROM knowledge.identity_candidate AS decision
CROSS JOIN LATERAL knowledge.identity_latest_transition(
    decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id) AS latest
JOIN knowledge.hatvp_parliament_decision_evidence AS proof
    ON (proof.transition_id, proof.canonical_observation_id, proof.alias_observation_id) =
       (latest.id, decision.claim_observation_id, decision.decision_observation_id)
WHERE (decision.method, decision.rule_version) = ('exact_hatvp_parliament_declaration', 1)
  AND decision.state IN ('confirmed', 'ambiguous') AND latest.current_state = decision.state;

CREATE OR REPLACE VIEW knowledge.government_confirmed_decision_evidence AS
SELECT proof.canonical_id, proof.jorf_id, proof.hatvp_id, proof.dila_observation_id, proof.jorf_observation_id,
       proof.hatvp_observation_id, proof.hatvp_declaration_observation_id, proof.reference_id,
       proof.official_reference, proof.starts_on, proof.uses_signature
FROM (
    SELECT decision.claimant_id AS canonical_id, decision.subject_id AS hatvp_id, evidence.*,
           count(*) OVER (PARTITION BY decision.subject_id) AS proofs_for_declarant
    FROM knowledge.identity_candidate AS decision
    CROSS JOIN LATERAL knowledge.identity_latest_transition(
        decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id) AS latest
    JOIN knowledge.government_identity_decision_evidence AS evidence ON evidence.transition_id = latest.id
    WHERE (decision.method, decision.rule_version, decision.state) = ('government_appointment', 1, 'confirmed')
      AND latest.current_state = 'confirmed'
      AND latest.proof_fingerprint = knowledge.identity_proof_fingerprint(jsonb_build_array(
          knowledge.government_identity_proof_item(
              evidence.jorf_observation_id, evidence.hatvp_observation_id, evidence.jorf_id, evidence.reference_id,
              evidence.official_reference, evidence.starts_on, evidence.uses_signature)))
) AS proof
WHERE proof.proofs_for_declarant = 1
  AND proof.canonical_id <> proof.jorf_id AND proof.canonical_id <> proof.hatvp_id AND proof.jorf_id <> proof.hatvp_id;

CREATE OR REPLACE VIEW knowledge.lobbying_confirmed_decision_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       evidence.proof, transition.id AS transition_id, transition.proof_fingerprint
FROM knowledge.identity_candidate AS decision
CROSS JOIN LATERAL knowledge.identity_latest_transition(
    decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id) AS transition
JOIN knowledge.lobbying_documented_decision_evidence AS evidence
    ON evidence.transition_id = transition.id
    AND ((evidence.proof).canonical_observation_id, (evidence.proof).alias_observation_id,
         (evidence.proof).canonical_id, (evidence.proof).alias_id) =
        (decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id)
LEFT JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
WHERE (decision.method, decision.rule_version) = ('documented_lobbying_career', 1)
  AND decision.state = 'confirmed' AND transition.current_state = 'confirmed'
  AND decision.reference_id = 'siren:' || (evidence.proof).siren
  AND transition.proof_fingerprint = knowledge.lobbying_identity_proof_fingerprint(
      evidence.proof, mobility.planned_position_observation_id, mobility.planned_organization_observation_id,
      mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id);

CREATE OR REPLACE VIEW knowledge.senate_biography_current_decision_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.reference_id AS actor_key, decision.state, proof.*
FROM knowledge.identity_candidate AS decision
JOIN ingestion.person_observation AS actor
    ON (actor.observation_id, actor.source_entity_id) = (decision.claim_observation_id, decision.reference_id)
JOIN knowledge.identity_evidence AS canonical
    ON (canonical.observation_id, canonical.entity_id) = (decision.claim_observation_id, decision.claimant_id)
JOIN knowledge.identity_evidence AS alias
    ON (alias.observation_id, alias.entity_id) = (decision.decision_observation_id, decision.subject_id)
CROSS JOIN LATERAL knowledge.identity_latest_transition(
    decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id) AS transition
JOIN knowledge.senate_biography_decision_evidence AS proof ON proof.transition_id = transition.id
WHERE (decision.method, decision.rule_version) = ('senate_biography_mandates', 1)
  AND decision.state IN ('confirmed', 'ambiguous') AND transition.current_state = decision.state
  AND transition.proof_fingerprint = knowledge.senate_biography_proof_fingerprint(
      proof.senate_batch_id, proof.biography_batch_id, proof.senate_organization_observation_id,
      proof.biography_organization_observation_id, proof.biography_position_observation_id,
      proof.first_mandate_observation_id, proof.last_mandate_observation_id, proof.mandate_observation_ids);
