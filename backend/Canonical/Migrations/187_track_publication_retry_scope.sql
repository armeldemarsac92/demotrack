ALTER TABLE ingestion.collection_schedule
    ADD COLUMN recent_start date,
    ADD COLUMN retry_for_recent boolean NOT NULL DEFAULT false;
