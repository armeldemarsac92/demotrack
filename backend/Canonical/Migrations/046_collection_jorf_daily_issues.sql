CREATE TABLE ingestion.collection_jorf_daily_issue (
    archive text PRIMARY KEY CHECK (archive <> ''),
    edition_order timestamp without time zone NOT NULL,
    outcome text NOT NULL CHECK (outcome IN ('invalid-edition', 'archive-unavailable', 'withdrawn')),
    last_checked_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
