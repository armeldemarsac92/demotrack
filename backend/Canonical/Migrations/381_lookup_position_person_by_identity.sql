-- Keep point reads of position proofs on the identity indexes.
CREATE OR REPLACE VIEW read_model.position AS
SELECT projected.observation_id, projected.person_id, projected.organization_id,
       detail.title, detail.normalized_title, detail.position_kind, detail.temporal_status,
       observation.observed_on, detail.effective_from, detail.effective_to,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references,
       coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END)
           AS effective_from_precision,
       coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END)
           AS effective_to_precision,
       detail.temporal_conflict, detail.declared_retained,
       projected.employer_person_id, projected.employer_position_observation_id
FROM read_model.projected_position AS projected
JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.public_observation AS observation ON observation.id = projected.observation_id
JOIN LATERAL (
    SELECT entity_id FROM read_model.identity WHERE entity_id = projected.person_id OFFSET 0
) AS person ON true
LEFT JOIN LATERAL (
    SELECT entity_id FROM read_model.identity WHERE entity_id = projected.organization_id OFFSET 0
) AS organization ON true
WHERE (projected.organization_id IS NULL OR organization.entity_id IS NOT NULL)
  AND read_model.position_source_proofs_are_public(projected, detail.position_kind);
