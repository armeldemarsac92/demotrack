CREATE OR REPLACE VIEW knowledge.senate_affiliation_search_lead AS
SELECT encode(sha256(convert_to(lead.normalized_name, 'UTF8')), 'hex') AS request_key,
       lead.given_name, lead.family_name, greatest(lead.opinion_date, lead.cabinet_end) AS after_on,
       lead.registry_document_id,
       ARRAY[lead.former_proof, lead.planned_role, lead.registry_position_proof,
             lead.legal_organization_observation_id] AS proofs
FROM knowledge.lobbying_mobility_leads() AS lead
WHERE lead.legal_organization_observation_id IS NOT NULL
  AND NOT read_model.documentary_exclusion_applies(lead.canonical_id, lead.registry_person, '{}')
  AND NOT EXISTS (
      SELECT FROM read_model.lobbying_documented_identity_proof AS evidence
      WHERE (evidence.canonical_id, evidence.alias_id, evidence.registry_position_observation_id,
             evidence.former_position_observation_id, evidence.siren) =
            (lead.canonical_id, lead.registry_person, lead.registry_position_proof, lead.former_proof, lead.siren)
  );

CREATE FUNCTION knowledge.refresh_senate_affiliation_search_requests()
RETURNS void LANGUAGE sql AS $$
    WITH inputs AS MATERIALIZED (
        SELECT request_key, max(registry_document_id) AS document_id,
               sha256(convert_to(jsonb_agg(DISTINCT proofs ORDER BY proofs)::text, 'UTF8')) AS fingerprint
        FROM knowledge.senate_affiliation_search_lead
        GROUP BY request_key
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority, documentary_input)
        SELECT 'senate-affiliation-search', request_key, document_id, 90, fingerprint
        FROM inputs ORDER BY request_key
        ON CONFLICT (kind, request_key) DO UPDATE
        SET documentary_input = EXCLUDED.documentary_input,
            documentary_generation = existing.documentary_generation + 1,
            input_revision = GREATEST(existing.input_revision, EXCLUDED.input_revision),
            next_attempt_at = CASE WHEN existing.lease_token IS NULL THEN statement_timestamp() ELSE existing.next_attempt_at END,
            attempts = 0,
            outcome = CASE WHEN existing.lease_token IS NULL THEN NULL ELSE existing.outcome END
        WHERE existing.outcome IS DISTINCT FROM 'withdrawn' AND (
            existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR
            (existing.outcome = 'lead-unavailable' AND existing.lease_token IS NULL AND existing.next_attempt_at IS NULL)
        )
    )
    UPDATE knowledge.enrichment_request AS existing
    SET documentary_input = NULL,
        documentary_generation = documentary_generation + 1,
        next_attempt_at = CASE WHEN lease_token IS NULL THEN NULL ELSE next_attempt_at END,
        attempts = 0,
        outcome = CASE WHEN lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
    WHERE existing.kind = 'senate-affiliation-search' AND existing.documentary_input IS NOT NULL
      AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND NOT EXISTS (SELECT FROM inputs WHERE inputs.request_key = existing.request_key);
$$;

SELECT knowledge.refresh_senate_affiliation_search_requests();
