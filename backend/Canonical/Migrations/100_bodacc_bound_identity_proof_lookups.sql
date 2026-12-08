-- Check the two projected identities by their exact keys once the position is known.
CREATE OR REPLACE VIEW ingestion.current_hatvp_bodacc_position AS
SELECT request.position_observation_id, request.position_key,
       role.person_id, role.organization_id, request.batch_id,
       request.person_observation_id, request.organization_observation_id, request.declaration_observation_id,
       request.position_locator, request.declaration_locator, request.request_hash
FROM ingestion.hatvp_bodacc_request AS request
JOIN ingestion.source AS active ON active.key = 'hatvp' AND active.revision = request.revision
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (active.key, active.revision)
CROSS JOIN LATERAL (
    SELECT person_id, organization_id, source, revision
    FROM read_model.projected_position
    WHERE observation_id = request.position_observation_id AND source = 'hatvp'
      AND external_id = request.position_key
      AND (revision, document_id) = (request.revision, request.document_id)
    LIMIT 1
) AS role
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.projected_identity
    WHERE entity_id = role.person_id AND (observation_id, source, revision) =
        (request.person_observation_id, role.source, role.revision)
    LIMIT 1
) AS person_identity
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.projected_identity
    WHERE entity_id = role.organization_id AND (observation_id, source, revision) =
        (request.organization_observation_id, role.source, role.revision)
    LIMIT 1
) AS organization_identity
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
