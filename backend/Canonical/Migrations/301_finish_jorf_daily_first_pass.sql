-- Preserve a completed attempt across short catch-up runs, even if an older mapping is still published.
ALTER TABLE ingestion.collection_jorf_daily_issue
    ADD COLUMN last_checked_mapping_revision integer CHECK (last_checked_mapping_revision > 0);
