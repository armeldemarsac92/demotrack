CREATE FUNCTION knowledge.documentary_request_admission_event()
RETURNS TABLE (event_id uuid, import_id uuid)
LANGUAGE sql STABLE AS $$
    SELECT event.event_id, event.import_id
    FROM events.event_journal AS event
    WHERE current_setting('demotrack.fact_origin', true) = 'observation_batch'
      AND event.event_id = nullif(current_setting('demotrack.projection_event_id', true), '')::uuid
      AND event.event_type = 'observation_batch_accepted';
$$;

CREATE OR REPLACE FUNCTION knowledge.reconcile_professional_affiliation_search_requests(
    needs knowledge.professional_affiliation_search_need[], person_keys text[], sirens text[])
RETURNS void LANGUAGE sql AS $$
    WITH providers AS (
        SELECT kind, by_person, CASE WHEN by_person THEN $2 ELSE $3 END AS keys
        FROM (VALUES ('senate-affiliation-search', true), ('assemblee-affiliation-search', true), ('groupe-sos-news', false))
            AS provider(kind, by_person)
    ), inputs AS MATERIALIZED (
        SELECT provider.kind, target.request_key, max(need.registry_document_id) AS document_id,
               sha256(convert_to(jsonb_agg(DISTINCT need.proofs ORDER BY need.proofs)::text, 'UTF8')) AS fingerprint,
               -- Every grouped lead must have a witness in the publication opening this search.
               CASE WHEN bool_and(EXISTS (
                   SELECT FROM ingestion.observation AS witness
                   WHERE witness.id = ANY(need.proofs) AND witness.batch_id = event.import_id
               )) THEN event.event_id END AS admission_event_id
        FROM unnest($1) AS need
        CROSS JOIN providers AS provider
        CROSS JOIN LATERAL (
            VALUES (CASE WHEN provider.by_person THEN need.person_request_key ELSE need.siren END)
        ) AS target(request_key)
        LEFT JOIN knowledge.documentary_request_admission_event() AS event ON true
        WHERE provider.keys IS NULL OR target.request_key = ANY(provider.keys)
        GROUP BY provider.kind, target.request_key, event.event_id
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS existing
            (kind, request_key, input_revision, priority, documentary_input, admission_event_id)
        SELECT kind, request_key, document_id, 90, fingerprint, admission_event_id FROM inputs ORDER BY kind, request_key
        ON CONFLICT (kind, request_key) DO UPDATE
        SET documentary_input = EXCLUDED.documentary_input,
            documentary_generation = existing.documentary_generation + 1,
            admission_event_id = CASE WHEN existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input
                                      THEN EXCLUDED.admission_event_id END,
            input_revision = GREATEST(existing.input_revision, EXCLUDED.input_revision),
            next_attempt_at = CASE WHEN existing.lease_token IS NULL THEN statement_timestamp() ELSE existing.next_attempt_at END,
            attempts = 0,
            outcome = CASE WHEN existing.lease_token IS NULL THEN NULL ELSE existing.outcome END
        WHERE existing.outcome IS DISTINCT FROM 'withdrawn' AND (
            existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR
            (existing.outcome = 'lead-unavailable' AND existing.lease_token IS NULL AND existing.next_attempt_at IS NULL)
        )
    )
    UPDATE knowledge.enrichment_request AS existing
    SET documentary_input = NULL,
        documentary_generation = documentary_generation + 1,
        admission_event_id = NULL,
        next_attempt_at = CASE WHEN lease_token IS NULL THEN NULL ELSE next_attempt_at END,
        attempts = 0,
        outcome = CASE WHEN lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
    WHERE existing.kind IN (
        SELECT provider.kind FROM providers AS provider
        WHERE provider.keys IS NULL OR existing.request_key = ANY(provider.keys)
    ) AND existing.documentary_input IS NOT NULL
      AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key));
$$;
