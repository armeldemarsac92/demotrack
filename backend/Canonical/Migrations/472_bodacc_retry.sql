-- An unchanged filing keeps its own deadline. A different input cancels the previous lease.
CREATE OR REPLACE FUNCTION knowledge.request_bodacc_mandates() RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH eligible AS MATERIALIZED (
        SELECT p.position_key, e.event_id, e.revision, decode(p.request_hash, 'hex') AS fingerprint
        FROM ingestion.eligible_bodacc_mandate AS p
        JOIN events.event_journal AS e ON e.import_id = p.batch_id
        WHERE NOT EXISTS (
            SELECT FROM ingestion.withdrawal AS w WHERE w.source IN ('bodacc', 'hatvp-bodacc')
              AND (w.scope = 'observation' AND w.external_id = p.position_key
                OR w.scope = 'document' AND w.external_id = 'bodacc:mandate-check:' || p.position_key)
        )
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
        documentary_input = EXCLUDED.documentary_input, lease_token = NULL, lease_expires_at = NULL,
        attempts = 0, continuation = NULL,
        next_attempt_at = CASE WHEN old.outcome IS DISTINCT FROM 'withdrawn'
            AND (old.documentary_input = EXCLUDED.documentary_input OR
                 old.documentary_input IS NULL AND old.input_revision = EXCLUDED.input_revision)
            THEN coalesce(old.next_attempt_at,
                CASE WHEN old.outcome IN ('retry', 'rate-limited', 'history-incomplete') THEN
                    greatest(statement_timestamp() + interval '24 hours',
                        (SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = 'bodacc'))
                END)
            ELSE EXCLUDED.next_attempt_at END,
        outcome = CASE WHEN old.outcome IS DISTINCT FROM 'withdrawn'
            AND (old.documentary_input = EXCLUDED.documentary_input OR
                 old.documentary_input IS NULL AND old.input_revision = EXCLUDED.input_revision)
            THEN old.outcome END
    WHERE old.admission_event_id IS DISTINCT FROM EXCLUDED.admission_event_id
       OR old.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR old.outcome = 'withdrawn'
       OR (old.next_attempt_at IS NULL AND old.outcome IN ('retry', 'rate-limited', 'history-incomplete'));
$$;

-- The current export is temporarily empty between acceptance and projection.
-- In that window the projection will rearm eligible requests itself.
SELECT knowledge.request_bodacc_mandates()
WHERE EXISTS (SELECT FROM ingestion.current_hatvp_parliament_export)
  AND EXISTS (
      SELECT FROM knowledge.enrichment_request
      WHERE kind = 'bodacc' AND next_attempt_at IS NULL AND outcome IN ('retry', 'rate-limited', 'history-incomplete')
  );
