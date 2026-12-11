SELECT pg_advisory_xact_lock(501794120947239668);

CREATE TABLE knowledge.identity_evidence_rejection (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    claim_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    decision_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    method text NOT NULL,
    rule_version integer NOT NULL,
    evidence_basis text NOT NULL CHECK (evidence_basis ~ '^[a-z][a-z0-9_]*$'),
    reason text NOT NULL CHECK (reason ~ '^[a-z][a-z0-9_]*$'),
    opened_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    closed_at timestamptz,
    FOREIGN KEY (method, rule_version) REFERENCES knowledge.identity_resolution_rule (method, rule_version)
);

CREATE UNIQUE INDEX identity_evidence_rejection_open_pair_idx
    ON knowledge.identity_evidence_rejection (method, rule_version, claim_observation_id, decision_observation_id)
    WHERE closed_at IS NULL;

CREATE INDEX identity_evidence_rejection_open_claimant_idx
    ON knowledge.identity_evidence_rejection (method, claimant_id, rule_version)
    WHERE closed_at IS NULL;

CREATE TRIGGER validate_identity_rejection_basis
BEFORE INSERT OR UPDATE OF method, rule_version, evidence_basis ON knowledge.identity_evidence_rejection
FOR EACH ROW EXECUTE FUNCTION knowledge.validate_identity_transition_basis();

CREATE OR REPLACE FUNCTION knowledge.keep_used_identity_rule_version() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_candidate AS decision
        WHERE (decision.method, decision.rule_version) = (OLD.method, OLD.rule_version)
    ) OR EXISTS (
        SELECT FROM knowledge.identity_resolution_transition AS event
        WHERE (event.method, event.rule_version) = (OLD.method, OLD.rule_version)
    ) OR EXISTS (
        SELECT FROM knowledge.identity_evidence_rejection AS rejection
        WHERE (rejection.method, rejection.rule_version) = (OLD.method, OLD.rule_version)
    ) THEN
        RAISE EXCEPTION 'Register a new identity rule version to change % version %', OLD.method, OLD.rule_version
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;
