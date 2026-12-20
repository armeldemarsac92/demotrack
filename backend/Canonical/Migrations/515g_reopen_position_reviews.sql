-- Reuse the archived verification locally. Rights are checked again by
-- admission and an unchanged collection may now have additional proofs.
UPDATE ingestion.biography_capture capture
SET completed = false
WHERE capture.ready AND capture.completed AND EXISTS (
    SELECT FROM knowledge.document_analysis_binding b
    JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
    JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
    WHERE b.input_document_id = ANY(capture.members)
      AND a.contract_version = 'verified-positions-v1' AND a.prompt_version = '3'
      AND a.conversion_generation < 7 AND a.status = 'response_received'
      AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
);
