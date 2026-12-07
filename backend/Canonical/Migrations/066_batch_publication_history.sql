CREATE TABLE knowledge.batch_publication (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    published_at timestamptz DEFAULT clock_timestamp()
);

-- Existing projection pointers and projected JORF articles prove that the batch
-- ran. A delivery receipt alone also exists for skipped, superseded batches.
WITH already_published AS (
    SELECT source, revision FROM knowledge.source_projection
    UNION
    SELECT source, revision FROM knowledge.scope_projection
    UNION
    SELECT source, revision FROM read_model.projected_nominal_decision WHERE source = 'jorf'
)
INSERT INTO knowledge.batch_publication (batch_id, published_at)
SELECT batch.id, min(receipt.received_at)
FROM already_published AS published
JOIN ingestion.batch AS batch USING (source, revision)
LEFT JOIN events.event_journal AS journal
    ON journal.import_id = batch.id AND journal.event_type = 'observation_batch_accepted'
LEFT JOIN events.consumer_receipts AS receipt
    ON receipt.event_id = journal.event_id AND receipt.consumer_name = 'canonical_identity'
GROUP BY batch.id;
