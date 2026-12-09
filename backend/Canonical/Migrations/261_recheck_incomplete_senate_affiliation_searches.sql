-- The annex reader can now recognize a bullet outside the formatted employer label.
UPDATE knowledge.enrichment_request
SET next_attempt_at = statement_timestamp()
WHERE kind = 'senate-affiliation-search' AND outcome = 'incomplete-search'
  AND documentary_input IS NOT NULL AND lease_token IS NULL AND next_attempt_at > statement_timestamp();
