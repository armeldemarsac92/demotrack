-- Existing histories were restricted to previously projected originals.
-- Keep these admissions, without treating skipped deliveries as publications.
INSERT INTO ingestion.position_snapshot(batch_id, input_document_id, corrections)
SELECT DISTINCT b.id, b.document_id, '[]'::jsonb
FROM ingestion.position_history h
JOIN ingestion.batch b ON b.id = h.origin_batch
JOIN knowledge.snapshot_publication released ON released.batch_id = b.id
ON CONFLICT DO NOTHING;

ALTER TABLE ingestion.position_history DROP CONSTRAINT position_history_origin_batch_fkey,
    ADD FOREIGN KEY (origin_batch) REFERENCES ingestion.position_snapshot(batch_id);
