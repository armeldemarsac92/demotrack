CREATE TABLE knowledge.government_identity_recheck (
    normalized_name text PRIMARY KEY CHECK (normalized_name <> '')
);

CREATE VIEW knowledge.government_identity_claim AS
SELECT claim.*, detail.title AS assignment_title
FROM knowledge.identity_reference_claim AS claim
JOIN ingestion.position_observation AS detail ON detail.observation_id = claim.observation_id
WHERE claim.source = 'dila' AND claim.rule_version = 2 AND claim.normalized_name <> ''
  AND claim.reference_id ~ '^JORFTEXT[0-9]{12}(#JORFARTI[0-9]{12})?$'
  AND (detail.normalized_title IN ('ministre', 'premier ministre', 'premiere ministre')
       OR starts_with(detail.normalized_title, 'ministre '));

CREATE VIEW knowledge.government_identity_decision_name AS
SELECT candidate.claim_observation_id, candidate.decision_observation_id, person.normalized_name
FROM knowledge.identity_candidate AS candidate
JOIN ingestion.position_observation AS assignment ON assignment.observation_id = candidate.claim_observation_id
JOIN ingestion.batch AS batch ON batch.id = assignment.batch_id AND batch.source = 'dila'
JOIN ingestion.person_observation AS person
    ON (person.batch_id, person.source_entity_id) = (assignment.batch_id, assignment.person_key)
WHERE candidate.method = 'government_appointment' AND candidate.rule_version = 1
  AND person.normalized_name <> '';

INSERT INTO knowledge.government_identity_recheck (normalized_name)
SELECT normalized_name FROM knowledge.government_identity_claim
UNION
SELECT decision.normalized_name
FROM knowledge.government_identity_decision_name AS decision
JOIN knowledge.identity_candidate AS candidate USING (claim_observation_id, decision_observation_id)
WHERE candidate.method = 'government_appointment' AND candidate.rule_version = 1
  AND candidate.state <> 'superseded';
