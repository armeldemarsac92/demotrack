CREATE OR REPLACE VIEW read_model.nominal_decision AS
SELECT projected.*, decision.decision_kind, decision.title, decision.excerpt, decision.published_on,
       decision.signed_on, decision.effective_on, decision.context_locator, decision.context_excerpt,
       observation.locator, subject.display_name AS subject_name
FROM read_model.projected_nominal_decision AS projected
JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.projected_identity AS subject ON subject.entity_id = projected.subject_id
WHERE NOT EXISTS (
    SELECT FROM (VALUES
        (projected.source, 'document', projected.document_key),
        (projected.source, 'observation', projected.external_id),
        (projected.source, 'observation', projected.source_record_id),
        (subject.source, 'document', subject.document_key),
        (subject.source, 'observation', subject.external_id),
        (subject.source, 'observation', subject.source_record_id)
    ) AS key(source, scope, external_id)
    JOIN ingestion.withdrawal AS withdrawal USING (source, scope, external_id)
);

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, candidate.reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
JOIN read_model.projected_nominal_decision AS decision ON decision.observation_id = candidate.decision_observation_id
    AND decision.subject_id = candidate.subject_id
JOIN read_model.projected_identity AS subject ON subject.entity_id = candidate.subject_id
WHERE candidate.state = 'confirmed' AND NOT EXISTS (
    SELECT FROM (VALUES
        (assignment.source, 'document', assignment.document_key),
        (assignment.source, 'observation', assignment.external_id),
        (assignment.source, 'observation', assignment.source_record_id),
        (claimant.source, 'document', claimant.document_key),
        (claimant.source, 'observation', claimant.external_id),
        (claimant.source, 'observation', claimant.source_record_id),
        (organization.source, 'document', organization.document_key),
        (organization.source, 'observation', organization.external_id),
        (organization.source, 'observation', organization.source_record_id),
        (decision.source, 'document', decision.document_key),
        (decision.source, 'observation', decision.external_id),
        (decision.source, 'observation', decision.source_record_id),
        (subject.source, 'document', subject.document_key),
        (subject.source, 'observation', subject.external_id),
        (subject.source, 'observation', subject.source_record_id)
    ) AS key(source, scope, external_id)
    JOIN ingestion.withdrawal AS withdrawal USING (source, scope, external_id)
);
