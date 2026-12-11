CREATE TABLE knowledge.nominal_evidence_recheck (
    claimant_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 3),
    next_attempt_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    completed_at timestamptz,
    failed_at timestamptz,
    CHECK (completed_at IS NULL OR failed_at IS NULL)
);

INSERT INTO knowledge.nominal_evidence_recheck (claimant_id)
SELECT claimant_id FROM knowledge.identity_reference_claim WHERE rule_version = 2
UNION
SELECT claimant_id FROM knowledge.dated_appointment_claim;

CREATE INDEX nominal_evidence_recheck_due_idx
    ON knowledge.nominal_evidence_recheck (next_attempt_at, claimant_id)
    WHERE completed_at IS NULL AND failed_at IS NULL;
