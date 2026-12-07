CREATE SCHEMA events;

CREATE TABLE events.event_journal (
    event_id uuid PRIMARY KEY,
    event_type text NOT NULL CHECK (event_type <> ''),
    import_id uuid NOT NULL,
    source text NOT NULL CHECK (btrim(source) <> ''),
    revision bigint NOT NULL CHECK (revision > 0),
    contract_version integer NOT NULL CHECK (contract_version > 0),
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

CREATE TABLE events.outbox (
    event_id uuid PRIMARY KEY REFERENCES events.event_journal (event_id),
    status text NOT NULL DEFAULT 'pending',
    available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    lease_token uuid,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    published_at timestamptz,
    failed_at timestamptz,
    last_failure text,
    CHECK (
        (status = 'pending' AND published_at IS NULL AND failed_at IS NULL)
        OR (status = 'published' AND lease_token IS NULL AND published_at IS NOT NULL AND failed_at IS NULL AND last_failure IS NULL)
        OR (status = 'failed' AND lease_token IS NULL AND published_at IS NULL AND failed_at IS NOT NULL AND last_failure IS NOT NULL)
    )
);

CREATE INDEX outbox_pending ON events.outbox (available_at, event_id) WHERE status = 'pending';

CREATE TABLE events.consumer_receipts (
    consumer_name text NOT NULL CHECK (btrim(consumer_name) <> ''),
    event_id uuid NOT NULL REFERENCES events.event_journal (event_id),
    received_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (consumer_name, event_id)
);
