UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
WHERE request.kind = 'employer-affiliation'
  AND request.outcome = 'no-documentary-claim' AND request.lease_token IS NULL
  AND request.next_attempt_at > statement_timestamp()
  AND EXISTS (
      SELECT FROM knowledge.employer_affiliation_needed AS lead
      WHERE lead.request_key = request.request_key AND lead.legal_organization_observation_id IS NOT NULL
  );
