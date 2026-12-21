-- The resolution and its journal are written by PersonRecordResolution.
-- Only the two original, still published records can exhibit its proof.
CREATE VIEW read_model.person_record_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id,
       d.claim_observation_id, d.decision_observation_id, d.reference_id, d.rule_version, d.method,
       d.claim_observation_id AS canonical_observation_id, d.decision_observation_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM knowledge.identity_candidate d
CROSS JOIN LATERAL (
    SELECT person.observation_id FROM read_model.published_identity person
    LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = person.observation_id
    JOIN ingestion.person_birth_date birth ON birth.observation_id = coalesce(origin.origin_id, person.observation_id)
    WHERE (person.entity_id, person.observation_id) = (d.claimant_id, d.claim_observation_id)
    LIMIT 1
) a
CROSS JOIN LATERAL (
    SELECT person.observation_id FROM read_model.published_identity person
    LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = person.observation_id
    JOIN ingestion.person_birth_date birth ON birth.observation_id = coalesce(origin.origin_id, person.observation_id)
    WHERE (person.entity_id, person.observation_id) = (d.subject_id, d.decision_observation_id)
    LIMIT 1
) b
WHERE d.method = 'corroborated_person_records' AND d.rule_version = 1 AND d.state = 'confirmed'
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawn_person_profile w WHERE w.id IN (d.claimant_id, d.subject_id)
  );

CREATE OR REPLACE VIEW read_model.current_person_link AS
SELECT canonical_id, alias_id FROM read_model.non_government_person_link
UNION
SELECT canonical_id, alias_id FROM read_model.government_identity
UNION
SELECT canonical_id, alias_id FROM read_model.official_affiliation_identity
UNION
SELECT canonical_id, alias_id FROM read_model.reviewed_hearing_identity
UNION
SELECT canonical_id, alias_id FROM read_model.person_record_evidence;

-- Revisit already admitted records even if the previous sweep was complete.
UPDATE knowledge.identity_reconciliation_progress
SET inputs = NULL, started_at = NULL, phase = 'Identifiers', last_key = NULL, changed = false,
    pending = NULL, expires_at = NULL, provider_sources = 0, offices = 0, holder_names = 0
WHERE family = 'identity' AND scope = '';
