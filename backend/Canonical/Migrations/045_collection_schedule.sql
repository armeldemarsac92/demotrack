CREATE TABLE ingestion.collection_provider (
    provider text PRIMARY KEY CHECK (provider <> ''),
    blocked_until timestamptz,
    lease_token uuid,
    lease_expires_at timestamptz,
    CHECK ((lease_token IS NULL) = (lease_expires_at IS NULL))
);

CREATE TABLE ingestion.collection_schedule (
    source text NOT NULL CHECK (source <> ''),
    selector text NOT NULL,
    provider text NOT NULL REFERENCES ingestion.collection_provider (provider),
    cadence interval CHECK (cadence > interval '0'),
    next_due_at timestamptz DEFAULT statement_timestamp(),
    lease_token uuid,
    lease_expires_at timestamptz,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    last_outcome text CHECK (last_outcome <> ''),
    last_revision bigint CHECK (last_revision >= 0),
    last_started_at timestamptz,
    last_finished_at timestamptz,
    last_succeeded_at timestamptz,
    PRIMARY KEY (source, selector),
    CHECK ((lease_token IS NULL) = (lease_expires_at IS NULL)),
    CHECK (lease_token IS NULL OR next_due_at IS NOT NULL)
);
