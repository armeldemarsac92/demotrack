ALTER TABLE knowledge.enrichment_request ADD COLUMN continuation text;

-- Admissions can change documentary input even while a request is leased.
CREATE FUNCTION knowledge.clear_stale_enrichment_continuation() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.continuation := NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER clear_stale_enrichment_continuation
    BEFORE UPDATE OF input_revision, documentary_generation ON knowledge.enrichment_request
    FOR EACH ROW
    WHEN (NEW.continuation IS NOT NULL AND
          (OLD.input_revision, OLD.documentary_generation) IS DISTINCT FROM
          (NEW.input_revision, NEW.documentary_generation))
    EXECUTE FUNCTION knowledge.clear_stale_enrichment_continuation();

UPDATE knowledge.enrichment_request
SET next_attempt_at = statement_timestamp()
WHERE kind = 'senate-affiliation-search' AND outcome = 'incomplete-search'
  AND documentary_input IS NOT NULL AND lease_token IS NULL AND next_attempt_at > statement_timestamp();
