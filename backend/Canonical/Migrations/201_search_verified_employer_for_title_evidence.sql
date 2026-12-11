CREATE OR REPLACE VIEW knowledge.employer_affiliation_lookup AS
SELECT encode(sha256(convert_to(
           jsonb_build_array(lead.plan_key, lead.siren, lead.website_origin)::text, 'UTF8')), 'hex') AS request_key,
       lead.*
FROM knowledge.lobbying_mobility_leads() AS lead
WHERE lead.website_origin ~ '^https?://[^/]+$'
  AND (lead.registry_title = lead.proposed_title OR lead.legal_organization_observation_id IS NOT NULL);

-- Revisit verified employers whose declared title is distinct from the project.
-- Identity evidence keeps its current title checks.
UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
WHERE NOT claim.pending AND EXISTS (
    SELECT FROM knowledge.employer_affiliation_lookup AS lead
    WHERE lead.former_proof = claim.observation_id
      AND lead.legal_organization_observation_id IS NOT NULL
      AND lead.registry_title <> lead.proposed_title
      AND NOT EXISTS (
          SELECT FROM knowledge.enrichment_request AS existing
          WHERE (existing.kind, existing.request_key) = ('employer-affiliation', lead.request_key)
      )
);
