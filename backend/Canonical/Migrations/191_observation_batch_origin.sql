CREATE TABLE ingestion.batch_origin (
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    execution_origin text NOT NULL CHECK (execution_origin IN (
        'manual_import', 'scheduled_collection', 'worker_enrichment', 'cli_enrichment'
    )),
    first_observed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    introduced boolean NOT NULL,
    PRIMARY KEY (batch_id, execution_origin)
);

CREATE UNIQUE INDEX batch_origin_introduction_idx ON ingestion.batch_origin (batch_id) WHERE introduced;
