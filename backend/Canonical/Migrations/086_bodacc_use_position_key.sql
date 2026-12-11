-- Each request identifies one projected position by its primary key. Keep that lookup
-- bounded so queueing a batch does not scan all HATVP positions for each request.
CREATE OR REPLACE VIEW ingestion.current_hatvp_bodacc_position AS
SELECT request.position_observation_id, request.position_key,
       role.person_id, role.organization_id, request.batch_id,
       request.person_observation_id, request.organization_observation_id, request.declaration_observation_id,
       request.position_locator, request.declaration_locator, request.request_hash
FROM ingestion.hatvp_bodacc_request AS request
CROSS JOIN LATERAL (
    SELECT person_id, organization_id, source, revision
    FROM read_model.projected_position
    WHERE observation_id = request.position_observation_id AND source = 'hatvp'
      AND external_id = request.position_key
      AND (revision, document_id) = (request.revision, request.document_id)
    LIMIT 1
) AS role
JOIN ingestion.source AS active ON active.key = role.source AND active.revision = role.revision
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (role.source, role.revision)
JOIN read_model.projected_identity AS person_identity ON person_identity.entity_id = role.person_id
    AND (person_identity.observation_id, person_identity.source, person_identity.revision) =
        (request.person_observation_id, role.source, role.revision)
JOIN read_model.projected_identity AS organization_identity ON organization_identity.entity_id = role.organization_id
    AND (organization_identity.observation_id, organization_identity.source, organization_identity.revision) =
        (request.organization_observation_id, role.source, role.revision)
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.position_observation_id LIMIT 1
) AS position_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.declaration_observation_id LIMIT 1
) AS declaration_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.person_observation_id AND assertion_kind = 'declaration'
      AND source_record_id = request.source_record_id
    LIMIT 1
) AS person_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.organization_observation_id AND assertion_kind = 'declaration'
      AND source_record_id = request.source_record_id
    LIMIT 1
) AS organization_evidence;
