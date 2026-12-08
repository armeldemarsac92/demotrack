UPDATE knowledge.enrichment_request AS request
SET next_attempt_at = statement_timestamp()
WHERE request.kind = 'senate-affiliation-search'
  AND request.outcome IN ('no-documentary-claim', 'incomplete-search')
  AND request.lease_token IS NULL
  AND request.next_attempt_at > statement_timestamp()
  AND EXISTS (
      SELECT FROM knowledge.senate_affiliation_search_lead AS lead
      WHERE lead.request_key = request.request_key
  );
