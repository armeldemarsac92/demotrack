-- Use the same lock order as the identity projector and earlier upgrades.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE VIEW knowledge.senate_biography_current_decision_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.reference_id AS actor_key, decision.state, proof.*
FROM knowledge.identity_candidate AS decision
JOIN ingestion.person_observation AS actor
    ON (actor.observation_id, actor.source_entity_id) = (decision.claim_observation_id, decision.reference_id)
JOIN knowledge.identity_evidence AS canonical
    ON (canonical.observation_id, canonical.entity_id) = (decision.claim_observation_id, decision.claimant_id)
JOIN knowledge.identity_evidence AS alias
    ON (alias.observation_id, alias.entity_id) = (decision.decision_observation_id, decision.subject_id)
CROSS JOIN LATERAL (
    SELECT event.id, event.current_state, event.proof_fingerprint
    FROM knowledge.identity_resolution_transition AS event
    WHERE (event.method, event.rule_version, event.claim_observation_id, event.decision_observation_id) =
          (decision.method, decision.rule_version, decision.claim_observation_id, decision.decision_observation_id)
    ORDER BY event.id DESC LIMIT 1
) AS transition
JOIN knowledge.senate_biography_decision_evidence AS proof ON proof.transition_id = transition.id
WHERE (decision.method, decision.rule_version) = ('senate_biography_mandates', 1)
  AND decision.state IN ('confirmed', 'ambiguous') AND transition.current_state = decision.state
  AND transition.proof_fingerprint = knowledge.senate_biography_proof_fingerprint(
      proof.senate_batch_id, proof.biography_batch_id, proof.senate_organization_observation_id,
      proof.biography_organization_observation_id, proof.biography_position_observation_id,
      proof.first_mandate_observation_id, proof.last_mandate_observation_id, proof.mandate_observation_ids);

CREATE OR REPLACE VIEW read_model.senate_biography_identity_proof AS
SELECT proof.canonical_id, proof.alias_id, proof.canonical_observation_id, proof.alias_observation_id,
       proof.biography_position_observation_id, proof.first_mandate_observation_id, proof.last_mandate_observation_id
FROM knowledge.senate_biography_current_decision_evidence AS proof
JOIN ingestion.batch AS senate ON senate.id = proof.senate_batch_id
JOIN ingestion.source AS active_senate ON (active_senate.key, active_senate.revision) = (senate.source, senate.revision)
JOIN knowledge.source_projection AS projected_senate ON (projected_senate.source, projected_senate.revision) = (senate.source, senate.revision)
JOIN ingestion.batch AS biography ON biography.id = proof.biography_batch_id
JOIN ingestion.source AS active_biography ON (active_biography.key, active_biography.revision) = (biography.source, biography.revision)
JOIN knowledge.source_projection AS projected_biography
    ON (projected_biography.source, projected_biography.revision) = (biography.source, biography.revision)
WHERE proof.state = 'confirmed'
  AND read_model.senate_biography_proofs_are_public(proof.actor_key, proof.mandate_observation_ids || ARRAY[
      proof.canonical_observation_id, proof.alias_observation_id, proof.senate_organization_observation_id,
      proof.biography_organization_observation_id, proof.biography_position_observation_id
  ]);

CREATE VIEW read_model.visible_senate_biography_identity_link AS
SELECT proof.* FROM read_model.senate_biography_identity_link_evidence AS proof
WHERE NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id);

UPDATE knowledge.identity_publication_proof_adapter
SET direct_rule_version = 1, proof_view = 'read_model.visible_senate_biography_identity_link'::regclass
WHERE method = 'senate_biography_mandates';

CREATE OR REPLACE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
JOIN knowledge.identity_publication_proof_adapter AS adapter
    ON (adapter.method, adapter.direct_rule_version) = (decision.method, decision.rule_version)
WHERE decision.state = 'confirmed'
UNION ALL
SELECT member.canonical_id, member.alias_id, 'government_appointment'
FROM knowledge.government_identity_member AS member;

-- The preceding worker can finish its writes during a rolling upgrade.
DROP TRIGGER refresh_identity_publication_insert ON knowledge.senate_biography_identity_link;
DROP TRIGGER refresh_identity_publication_update ON knowledge.senate_biography_identity_link;
DROP TRIGGER refresh_identity_publication_delete ON knowledge.senate_biography_identity_link;

SELECT knowledge.refresh_identity_publication(ARRAY(
    SELECT subject_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('senate_biography_mandates', 1, 'confirmed')
    UNION
    SELECT alias_id FROM knowledge.identity_publication_link WHERE method = 'senate_biography_mandates'
));
