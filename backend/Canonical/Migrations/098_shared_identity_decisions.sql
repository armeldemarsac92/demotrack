ALTER TABLE knowledge.identity_candidate
    ADD COLUMN method text NOT NULL DEFAULT 'nominal_document'
        CHECK (method IN ('nominal_document', 'exact_provider_id')),
    DROP CONSTRAINT identity_candidate_claim_observation_id_fkey,
    DROP CONSTRAINT identity_candidate_decision_observation_id_fkey,
    DROP CONSTRAINT identity_candidate_contradiction_observation_id_fkey,
    ADD FOREIGN KEY (claim_observation_id) REFERENCES ingestion.observation (id),
    ADD FOREIGN KEY (decision_observation_id) REFERENCES ingestion.observation (id),
    ADD FOREIGN KEY (contradiction_observation_id) REFERENCES ingestion.observation (id);

ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN method text NOT NULL DEFAULT 'nominal_document'
        CHECK (method IN ('nominal_document', 'exact_provider_id')),
    DROP CONSTRAINT identity_resolution_transitio_contradiction_observation_id_fkey,
    ADD FOREIGN KEY (contradiction_observation_id) REFERENCES ingestion.observation (id);

WITH backfilled AS (
    INSERT INTO knowledge.identity_candidate (
        claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id,
        rule_version, state, method
    )
    SELECT canonical_observation_id, alias_observation_id, canonical_id, alias_id, source_entity_id,
           1, 'confirmed', 'exact_provider_id'
    FROM knowledge.assemblee_identity_link
    ON CONFLICT (claim_observation_id, decision_observation_id, rule_version) DO NOTHING
    RETURNING claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
)
INSERT INTO knowledge.identity_resolution_transition (
    claim_observation_id, decision_observation_id, rule_version, current_state, occurred_at, method
)
SELECT claim_observation_id, decision_observation_id, rule_version, state, evaluated_at, method
FROM backfilled;

DROP FUNCTION knowledge.refresh_assemblee_identity_links() RESTRICT;
