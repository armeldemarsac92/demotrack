CREATE FUNCTION ingestion.mobility_opinion_enrichment_priority(opinion_on date, today date)
RETURNS integer LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT CASE WHEN opinion_on >= today - interval '1 year' THEN 15 ELSE 10 END;
$$;

WITH current_opinions AS (
    SELECT proof.external_id,
           ingestion.mobility_opinion_enrichment_priority(
               opinion.opinion_on, (statement_timestamp() AT TIME ZONE 'UTC')::date) AS priority
    FROM ingestion.ethics_opinion_observation AS opinion
    JOIN ingestion.batch AS batch ON batch.id = opinion.batch_id
        AND batch.source = 'ethics' AND batch.publication_scope = ''
    JOIN ingestion.public_observation AS proof ON proof.id = opinion.observation_id
    WHERE read_model.source_edition_is_current(batch.source, batch.revision)
)
UPDATE knowledge.enrichment_request AS request
SET priority = opinion.priority
FROM current_opinions AS opinion
WHERE request.kind = 'hatvp-mobility-opinions' AND request.request_key = opinion.external_id
  AND request.next_attempt_at IS NOT NULL AND request.lease_token IS NULL
  AND request.priority < opinion.priority;
