ALTER TABLE ingestion.collection_jorf_daily_issue
    DROP CONSTRAINT collection_jorf_daily_issue_outcome_check,
    ADD CONSTRAINT collection_jorf_daily_issue_outcome_check
        CHECK (outcome IN ('announced', 'invalid-edition', 'archive-unavailable', 'withdrawn'));
