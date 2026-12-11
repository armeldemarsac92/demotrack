-- Preserve the prior run status and all accepted batches and withdrawals.
UPDATE ingestion.collection_schedule
SET cadence = NULL, next_due_at = NULL, lease_token = NULL, lease_expires_at = NULL
WHERE source IN ('biographies', 'documented-transitions', 'wikidata');

-- Older workers cannot re-enable these schedules during an upgrade.
ALTER TABLE ingestion.collection_schedule ADD CONSTRAINT historical_manual_collection_retired
    CHECK (source NOT IN ('biographies', 'documented-transitions', 'wikidata')
        OR (cadence IS NULL AND next_due_at IS NULL AND lease_token IS NULL));
