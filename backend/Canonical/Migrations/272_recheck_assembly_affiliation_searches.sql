-- The report facet and later pages make earlier negative results worth revisiting.
UPDATE knowledge.enrichment_request
SET next_attempt_at = statement_timestamp()
WHERE kind = 'assemblee-affiliation-search' AND outcome IN ('incomplete-search', 'no-documentary-claim')
  AND documentary_input IS NOT NULL AND lease_token IS NULL AND next_attempt_at > statement_timestamp();
