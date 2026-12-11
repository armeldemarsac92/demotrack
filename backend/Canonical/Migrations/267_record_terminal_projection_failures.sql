ALTER TABLE events.outbox
    ADD COLUMN projection_generation bigint NOT NULL DEFAULT 0 CHECK (projection_generation >= 0),
    ADD COLUMN projection_failed_at timestamptz;
