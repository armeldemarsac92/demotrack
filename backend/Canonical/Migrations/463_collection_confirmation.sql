-- Reuse the timestamp already present on restored catalogue batches.
ALTER TABLE ingestion.batch ADD COLUMN IF NOT EXISTS last_confirmed_at timestamptz;
