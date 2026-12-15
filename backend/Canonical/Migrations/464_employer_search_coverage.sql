-- A previously filtered first page never established that the search was complete.
ALTER TABLE knowledge.employer_search
    ADD COLUMN provider_pages jsonb NOT NULL DEFAULT '[]',
    ADD COLUMN provider_coverage text NOT NULL DEFAULT 'unknown',
    DROP COLUMN status, DROP COLUMN reason;

UPDATE knowledge.employer_search
SET empty_attempts = 0,
    provider_coverage = CASE WHEN cardinality(proofs) > 0 THEN 'local' ELSE 'unknown' END;

ALTER TABLE knowledge.employer_search
    ADD COLUMN status text GENERATED ALWAYS AS (CASE
        WHEN provider_coverage NOT IN ('local', 'complete') THEN 'partial'
        WHEN cardinality(sirens) = 0 THEN 'no-match'
        WHEN cardinality(sirens) = 1 THEN 'awaiting-evidence' ELSE 'ambiguous' END) STORED,
    ADD COLUMN reason text GENERATED ALWAYS AS (CASE
        WHEN provider_coverage = 'more' THEN 'provider-next-page'
        WHEN provider_coverage = 'limited' THEN 'page-budget-exhausted'
        WHEN provider_coverage = 'changed' THEN 'provider-total-changed'
        WHEN provider_coverage = 'unknown' THEN 'unverified-coverage'
        WHEN cardinality(sirens) = 0 THEN 'no-diffusible-candidate'
        WHEN cardinality(sirens) = 1 THEN 'missing-documentary-proof'
        ELSE 'multiple-unproven-candidates' END) STORED;

UPDATE knowledge.enrichment_request AS q SET outcome = 'partial'
FROM knowledge.employer_search AS s
WHERE q.kind = 'entreprises' AND q.request_key = s.request_key AND s.provider_coverage = 'unknown'
  AND q.next_attempt_at IS NULL AND q.lease_token IS NULL
  AND q.outcome IN ('no-match', 'awaiting-evidence', 'ambiguous');

-- An older worker cannot advance beyond the first page on rollback.
DROP FUNCTION knowledge.queue_employer_names(int);
CREATE FUNCTION knowledge.queue_employer_names(batch_size int, resume_pages boolean DEFAULT false)
RETURNS TABLE(queued int, remaining int) LANGUAGE sql SET jit = off AS $$
    WITH due AS MATERIALIZED (
        SELECT i.request_key, i.event_id, i.revision, i.fingerprint,
               row_number() OVER (ORDER BY q.request_key IS NOT NULL DESC, s.checked_at,
                   (cardinality(i.local_sirens) > 0) DESC, i.shared DESC, i.mentions DESC, i.request_key) AS rank
        FROM knowledge.employer_input AS i
        LEFT JOIN knowledge.employer_search AS s USING (request_key)
        LEFT JOIN knowledge.enrichment_request AS q ON q.kind = 'entreprises' AND q.request_key = i.request_key
        WHERE q.lease_expires_at <= statement_timestamp()
           OR (q.next_attempt_at IS NULL AND (q.documentary_input IS DISTINCT FROM i.fingerprint
            OR (resume_pages AND s.provider_coverage IN ('more', 'unknown') AND q.outcome = 'partial')
            OR (q.outcome = 'rate-limited' AND NOT EXISTS (
                SELECT FROM knowledge.enrichment_provider_cooldown
                WHERE provider = 'entreprises' AND blocked_until > statement_timestamp()))
            OR (s.empty_attempts BETWEEN 1 AND 2 AND s.checked_at <= statement_timestamp() - interval '30 days'
                AND q.outcome = 'no-match')
            OR EXISTS (SELECT FROM unnest(s.provider_sirens) AS candidate
                       WHERE (candidate = ANY(s.sirens)) IS DISTINCT FROM
                             (candidate NOT IN (SELECT siren FROM knowledge.unavailable_employer))
                         AND q.outcome = s.status)))
    ), admitted AS (
        INSERT INTO knowledge.enrichment_request AS q
            (kind, request_key, input_revision, admission_event_id, priority, documentary_input)
        SELECT 'entreprises', request_key, revision, event_id, -rank, fingerprint
        FROM due WHERE rank <= batch_size ORDER BY rank
        ON CONFLICT (kind, request_key) DO UPDATE
        SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
            documentary_input = EXCLUDED.documentary_input, outcome = NULL, next_attempt_at = statement_timestamp(),
            attempts = 0, lease_token = NULL, lease_expires_at = NULL
        WHERE q.next_attempt_at IS NULL OR q.lease_expires_at <= statement_timestamp()
        RETURNING 1
    )
    SELECT count(*)::int, (SELECT count(*)::int FROM due) - count(*)::int FROM admitted;
$$;

DROP FUNCTION knowledge.record_employer_search(text, bigint[], text[]);
CREATE FUNCTION knowledge.record_employer_search(
    target text, expected bigint[], candidates text[], page_number int DEFAULT NULL,
    total int DEFAULT NULL, received int DEFAULT NULL, digest text DEFAULT NULL
) RETURNS text LANGUAGE sql SET jit = off AS $$
    INSERT INTO knowledge.employer_search AS s
        (request_key, positions, proofs, provider_sirens, provider_checked_at, provider_pages,
         provider_coverage, sirens, empty_attempts)
    SELECT target, i.positions, i.proofs, provider.sirens,
           CASE WHEN candidates IS NULL THEN previous.provider_checked_at ELSE statement_timestamp() END,
           CASE WHEN page_number IS NULL THEN coalesce(previous.provider_pages, '[]')
                ELSE (CASE WHEN page_number = 1 THEN '[]' ELSE previous.provider_pages END) ||
                     jsonb_build_object('provider', 'recherche-entreprises.api.gouv.fr/search',
                         'page', page_number, 'total', total, 'received', received, 'sha256', digest,
                         'sirens', candidates, 'checked', statement_timestamp()) END,
           provider.coverage, available.sirens,
           CASE WHEN cardinality(available.sirens) > 0 THEN 0
                WHEN provider.coverage = 'more' AND i.positions = previous.positions THEN previous.empty_attempts
                WHEN provider.coverage <> 'complete' THEN 0
                WHEN i.positions = previous.positions THEN previous.empty_attempts + 1 ELSE 1 END
    FROM knowledge.current_employer(target) AS i
    LEFT JOIN knowledge.employer_search AS previous ON previous.request_key = target
    CROSS JOIN LATERAL (
        SELECT ARRAY(
            SELECT DISTINCT candidate FROM unnest(candidates ||
                CASE WHEN page_number = 1 THEN '{}' ELSE previous.provider_sirens END) AS candidate
            ORDER BY candidate
        ) AS sirens, CASE
            WHEN candidates IS NULL THEN 'local'
            WHEN page_number IS NULL THEN 'unknown'
            WHEN page_number > 1 AND (previous.provider_pages->0->>'total')::int <> total THEN 'changed'
            WHEN (page_number - 1) * 5 + received = total THEN 'complete'
            WHEN page_number >= 5 THEN 'limited'
            ELSE 'more' END AS coverage
    ) AS provider
    CROSS JOIN LATERAL (
        SELECT ARRAY(
            SELECT DISTINCT candidate FROM unnest(i.local_sirens || provider.sirens) AS candidate
            WHERE candidate NOT IN (SELECT siren FROM knowledge.unavailable_employer)
            ORDER BY candidate
        ) AS sirens
    ) AS available
    WHERE i.positions = expected AND (candidates IS NOT NULL OR cardinality(i.local_sirens) > 0)
      AND (page_number IS NULL OR page_number = 1 OR (previous.provider_coverage = 'more'
           AND previous.positions = i.positions AND previous.proofs = i.proofs
           AND jsonb_array_length(previous.provider_pages) + 1 = page_number))
    ON CONFLICT (request_key) DO UPDATE
    SET positions = EXCLUDED.positions, proofs = EXCLUDED.proofs, provider_sirens = EXCLUDED.provider_sirens,
        provider_checked_at = EXCLUDED.provider_checked_at, sirens = EXCLUDED.sirens, checked_at = EXCLUDED.checked_at,
        provider_pages = EXCLUDED.provider_pages, provider_coverage = EXCLUDED.provider_coverage,
        empty_attempts = EXCLUDED.empty_attempts
    RETURNING status;
$$;
