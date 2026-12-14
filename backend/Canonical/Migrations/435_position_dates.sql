-- Complete the compact schema for the dates and modality already stored on historical positions.
ALTER TABLE ingestion.position_observation
    ADD COLUMN IF NOT EXISTS source_published_on date,
    ADD COLUMN IF NOT EXISTS declared_retained boolean;
