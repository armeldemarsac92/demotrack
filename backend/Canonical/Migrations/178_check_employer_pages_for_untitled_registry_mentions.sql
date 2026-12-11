CREATE VIEW knowledge.employer_affiliation_lookup AS
SELECT encode(sha256(convert_to(
           jsonb_build_array(lead.plan_key, lead.siren, lead.website_origin)::text, 'UTF8')), 'hex') AS request_key,
       lead.*
FROM knowledge.lobbying_mobility_leads() AS lead
WHERE lead.website_origin ~ '^https?://[^/]+$'
  AND (
      lead.registry_title = lead.proposed_title
      OR (lead.legal_organization_observation_id IS NOT NULL
          AND lead.registry_title = knowledge.mobility_title_key('personne declaree comme chargee de la representation d interets'))
  );

-- Preserve the identity rule's title requirement when the lookup returns a document.
CREATE OR REPLACE VIEW knowledge.employer_affiliation_request AS
SELECT lead.* FROM knowledge.employer_affiliation_lookup AS lead
WHERE lead.registry_title = lead.proposed_title;

CREATE OR REPLACE VIEW knowledge.employer_affiliation_needed AS
SELECT lead.* FROM knowledge.employer_affiliation_lookup AS lead
WHERE NOT EXISTS (
    SELECT FROM knowledge.lobbying_recent_mobility_candidates() AS report
    WHERE (report.planned_position_observation_id, (report.proof).registry_position_observation_id) =
          (lead.planned_role, lead.registry_position_proof)
);

UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
WHERE NOT claim.pending AND EXISTS (
    SELECT FROM knowledge.employer_affiliation_lookup AS lead
    WHERE lead.former_proof = claim.observation_id AND lead.registry_title <> lead.proposed_title
);
