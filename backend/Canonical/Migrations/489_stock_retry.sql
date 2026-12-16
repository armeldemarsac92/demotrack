-- A failed stock attempt must not confirm an edition or delay daily catch-up.
ALTER TABLE ingestion.source ADD COLUMN stock_failed_at timestamptz;
