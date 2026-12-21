-- Continue both existing cursors without replaying any completed page.
-- The delivery policy is configured independently of the durable work key.
ALTER TABLE knowledge.identity_reconciliation_progress
    ADD COLUMN family text,
    ADD COLUMN scope text,
    ADD COLUMN expires_at timestamptz;

UPDATE knowledge.identity_reconciliation_progress
SET family = CASE WHEN local_proofs THEN 'official-declaration' ELSE 'identity' END,
    scope = CASE WHEN local_proofs THEN 'parliament' ELSE '' END,
    expires_at = CASE WHEN local_proofs AND started_at IS NOT NULL
                      THEN knowledge.next_declaration_expiry(started_at) END;

ALTER TABLE knowledge.identity_reconciliation_progress
    DROP COLUMN local_proofs,
    DROP CONSTRAINT identity_reconciliation_progress_phase_check,
    ADD CHECK (family <> '' AND phase <> ''),
    ADD PRIMARY KEY (family, scope);
