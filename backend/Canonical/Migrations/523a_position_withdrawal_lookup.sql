-- Keep both exclusions introduced in 419. A withdrawn original is identified
-- by its observation id. Looking up its title first scans every homonymous
-- position for each row in the requested page.
CREATE OR REPLACE VIEW read_model.position AS
SELECT p.* FROM read_model.supported_position p
WHERE NOT EXISTS (SELECT FROM read_model.secondary_document_position s WHERE s.observation_id = p.observation_id)
  AND NOT EXISTS (
      SELECT FROM knowledge.document_support s
      JOIN ingestion.observation original ON original.id = s.original_observation_id
      CROSS JOIN LATERAL (
          SELECT title FROM ingestion.position_observation
          WHERE observation_id = original.id LIMIT 1
      ) item
      WHERE s.source = p.source AND s.withdrawn_at IS NOT NULL
        AND original.external_id = p.external_id AND item.title = p.title)
  AND NOT EXISTS (
      SELECT FROM knowledge.document_support s
      JOIN read_model.supported_position original ON original.observation_id = s.original_observation_id
      WHERE s.external_id = p.external_id AND original.title = p.title
        AND p.organization_id IS NULL AND p.effective_from IS NULL AND p.effective_to IS NULL);
