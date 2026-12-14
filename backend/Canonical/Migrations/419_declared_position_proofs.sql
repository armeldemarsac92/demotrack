-- Record the native, unstructured role behind each approved detail.
-- A revoked item must not remain visible through the original collective title.
ALTER TABLE knowledge.document_support ADD COLUMN original_observation_id bigint
    REFERENCES ingestion.position_observation(observation_id);

CREATE OR REPLACE VIEW read_model.position AS
SELECT p.* FROM read_model.supported_position p
WHERE NOT EXISTS (SELECT FROM read_model.secondary_document_position s WHERE s.observation_id = p.observation_id)
  AND NOT EXISTS (
      SELECT FROM knowledge.document_support s
      JOIN ingestion.observation original ON original.id = s.original_observation_id
      JOIN ingestion.position_observation item ON item.observation_id = original.id
      WHERE s.source = p.source AND s.withdrawn_at IS NOT NULL
        AND original.external_id = p.external_id AND item.title = p.title)
  AND NOT EXISTS (
      -- A literal role already published by the XML needs no second copy.
      SELECT FROM knowledge.document_support s
      JOIN read_model.supported_position original ON original.observation_id = s.original_observation_id
      WHERE s.external_id = p.external_id AND original.title = p.title
        AND p.organization_id IS NULL AND p.effective_from IS NULL AND p.effective_to IS NULL);
