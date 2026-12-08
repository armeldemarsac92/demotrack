ALTER VIEW knowledge.professional_affiliation_search_need RENAME COLUMN senate_request_key TO person_request_key;

CREATE OR REPLACE FUNCTION knowledge.refresh_professional_affiliation_search_requests()
RETURNS void LANGUAGE sql AS $$
    WITH providers(kind, by_person) AS (
        VALUES ('senate-affiliation-search', true), ('assemblee-affiliation-search', true), ('groupe-sos-news', false)
    ), inputs AS MATERIALIZED (
        SELECT provider.kind, target.request_key, max(need.registry_document_id) AS document_id,
               sha256(convert_to(jsonb_agg(DISTINCT need.proofs ORDER BY need.proofs)::text, 'UTF8')) AS fingerprint
        FROM knowledge.professional_affiliation_search_need AS need
        CROSS JOIN providers AS provider
        CROSS JOIN LATERAL (
            VALUES (CASE WHEN provider.by_person THEN need.person_request_key ELSE need.siren END)
        ) AS target(request_key)
        GROUP BY provider.kind, target.request_key
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority, documentary_input)
        SELECT kind, request_key, document_id, 90, fingerprint FROM inputs ORDER BY kind, request_key
        ON CONFLICT (kind, request_key) DO UPDATE
        SET documentary_input = EXCLUDED.documentary_input,
            documentary_generation = existing.documentary_generation + 1,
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
        next_attempt_at = CASE WHEN lease_token IS NULL THEN NULL ELSE next_attempt_at END,
        attempts = 0,
        outcome = CASE WHEN lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
    WHERE existing.kind IN (SELECT kind FROM providers) AND existing.documentary_input IS NOT NULL
      AND existing.outcome IS DISTINCT FROM 'withdrawn'
      AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key));
$$;

SELECT knowledge.refresh_professional_affiliation_search_requests();
