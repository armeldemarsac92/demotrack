-- The registry has already admitted these SIRENs. Leave the schedule and any
-- active attempt intact while promoting the legal identity checks.
UPDATE knowledge.enrichment_request AS request
SET priority = 90
WHERE request.kind = 'entreprises' AND request.priority < 90
  AND request.outcome IS DISTINCT FROM 'withdrawn'
  AND EXISTS (
      SELECT FROM knowledge.lobbying_mobility_leads() AS lead
      WHERE lead.siren = request.request_key AND lead.legal_organization_observation_id IS NULL
  );
