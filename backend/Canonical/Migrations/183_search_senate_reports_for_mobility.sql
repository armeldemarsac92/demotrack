ALTER TABLE ingestion.senate_hearing_collection DROP CONSTRAINT senate_hearing_collection_mode_check;
ALTER TABLE ingestion.senate_hearing_collection ADD CHECK (mode IN ('catalogue', 'manual', 'search'));

CREATE VIEW knowledge.senate_affiliation_search_lead AS
SELECT encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex') AS request_key,
       lead.given_name, lead.family_name, greatest(lead.opinion_date, lead.cabinet_end) AS after_on,
       lead.registry_document_id,
       ARRAY[lead.former_proof, lead.planned_role, lead.registry_position_proof,
             lead.legal_organization_observation_id] AS proofs
FROM knowledge.lobbying_mobility_leads() AS lead
WHERE lead.legal_organization_observation_id IS NOT NULL
  AND NOT EXISTS (
      SELECT FROM read_model.lobbying_documented_identity_proof AS evidence
      WHERE (evidence.canonical_id, evidence.alias_id, evidence.registry_position_observation_id,
             evidence.former_position_observation_id, evidence.siren) =
            (lead.canonical_id, lead.registry_person, lead.registry_position_proof, lead.former_proof, lead.siren)
  );

INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, documentary_input)
SELECT 'senate-affiliation-search', request_key, max(registry_document_id), 90,
       sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8'))
FROM knowledge.senate_affiliation_search_lead
GROUP BY request_key ORDER BY request_key
ON CONFLICT (kind, request_key) DO NOTHING;
