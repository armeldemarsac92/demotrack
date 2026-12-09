-- The same documentary need can now reach documents hidden by the global search window.
UPDATE knowledge.enrichment_request
SET next_attempt_at = statement_timestamp()
WHERE kind = 'senate-affiliation-search' AND outcome IN ('incomplete-search', 'no-documentary-claim')
  AND documentary_input IS NOT NULL AND lease_token IS NULL AND next_attempt_at > statement_timestamp();
