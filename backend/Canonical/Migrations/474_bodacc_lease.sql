-- Admission, projection and lease recovery must agree on which checks are still allowed.
CREATE VIEW ingestion.bodacc_mandate_request AS
SELECT p.* FROM ingestion.eligible_bodacc_mandate AS p
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS w WHERE w.source IN ('bodacc', 'hatvp-bodacc')
      AND (w.scope = 'observation' AND w.external_id = p.position_key
        OR w.scope = 'document' AND w.external_id = 'bodacc:mandate-check:' || p.position_key)
);

CREATE OR REPLACE FUNCTION knowledge.request_bodacc_mandates() RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH eligible AS MATERIALIZED (
        SELECT p.position_key, e.event_id, e.revision, decode(p.request_hash, 'hex') AS fingerprint
        FROM ingestion.bodacc_mandate_request AS p
        JOIN events.event_journal AS e ON e.import_id = p.batch_id
    ), retired AS (
        UPDATE knowledge.enrichment_request AS old
        SET outcome = 'withdrawn', next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL
        WHERE old.kind = 'bodacc' AND old.outcome IS DISTINCT FROM 'withdrawn'
          AND NOT EXISTS (SELECT FROM eligible WHERE position_key = old.request_key)
    )
    INSERT INTO knowledge.enrichment_request AS old
        (kind, request_key, input_revision, priority, next_attempt_at, documentary_input, admission_event_id)
    SELECT 'bodacc', position_key, revision, 20, statement_timestamp(), fingerprint, event_id FROM eligible
    ON CONFLICT (kind, request_key) DO UPDATE
    SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
        documentary_input = EXCLUDED.documentary_input, continuation = NULL,
        -- A new revision fences the old writer. An unchanged mandate keeps its lease and attempt count.
        (lease_token, lease_expires_at, attempts, next_attempt_at, outcome) = (
            SELECT CASE WHEN same THEN old.lease_token END, CASE WHEN same THEN old.lease_expires_at END,
                   CASE WHEN same AND old.next_attempt_at IS NOT NULL THEN old.attempts ELSE 0 END,
                   CASE WHEN same THEN coalesce(old.next_attempt_at,
                       CASE WHEN old.outcome IN ('retry', 'rate-limited', 'history-incomplete') THEN
                           greatest(statement_timestamp() + interval '24 hours',
                               (SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = 'bodacc'))
                       END)
                   ELSE EXCLUDED.next_attempt_at END,
                   CASE WHEN same THEN old.outcome END
            FROM (SELECT old.outcome IS DISTINCT FROM 'withdrawn' AND
                         (old.documentary_input = EXCLUDED.documentary_input OR
                          old.documentary_input IS NULL AND old.input_revision = EXCLUDED.input_revision) AS same) AS input
        )
    WHERE old.admission_event_id IS DISTINCT FROM EXCLUDED.admission_event_id
       OR old.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR old.outcome = 'withdrawn'
       OR (old.next_attempt_at IS NULL AND old.outcome IN ('retry', 'rate-limited', 'history-incomplete'));
$$;
