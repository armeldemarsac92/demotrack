CREATE TABLE knowledge.enrichment_request (
    kind text NOT NULL CHECK (kind <> ''),
    request_key text NOT NULL CHECK (request_key <> ''),
    input_revision bigint NOT NULL CHECK (input_revision > 0),
    priority integer NOT NULL,
    next_attempt_at timestamptz DEFAULT statement_timestamp(),
    lease_token uuid,
    lease_expires_at timestamptz,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    outcome text CHECK (outcome <> ''),
    PRIMARY KEY (kind, request_key),
    CHECK ((lease_token IS NULL) = (lease_expires_at IS NULL)),
    CHECK (lease_token IS NULL OR next_attempt_at IS NOT NULL)
);

CREATE INDEX enrichment_request_due_idx
    ON knowledge.enrichment_request (kind, priority DESC, next_attempt_at, request_key)
    WHERE next_attempt_at IS NOT NULL;

CREATE TABLE knowledge.enrichment_provider_cooldown (
    provider text PRIMARY KEY CHECK (provider <> ''),
    blocked_until timestamptz NOT NULL
);
