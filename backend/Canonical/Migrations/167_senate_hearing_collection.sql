CREATE TABLE ingestion.senate_hearing_collection (
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    mode text NOT NULL CHECK (mode IN ('catalogue', 'manual')),
    selector text NOT NULL,
    first_checked_at timestamptz NOT NULL,
    last_checked_at timestamptz NOT NULL CHECK (last_checked_at >= first_checked_at),
    PRIMARY KEY (batch_id, mode)
);
