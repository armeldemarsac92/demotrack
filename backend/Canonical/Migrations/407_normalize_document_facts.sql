-- The accepted input for a normalization is the cited list, not the free-text interpretation.
ALTER TABLE knowledge.document_analysis_attempt
    ADD COLUMN raw_attempt_id uuid REFERENCES knowledge.document_analysis_attempt(id),
    ADD COLUMN raw_facts_sha256 text,
    ADD CONSTRAINT document_normalization_input CHECK (
        CASE WHEN origin_kind = 'document-facts' AND contract_version = 'normalized-facts-v1'
            THEN raw_attempt_id IS NOT NULL AND raw_attempt_id <> id
                 AND raw_facts_sha256 IS NOT NULL AND raw_facts_sha256 ~ '^[0-9a-f]{64}$'
            ELSE raw_attempt_id IS NULL AND raw_facts_sha256 IS NULL END);

CREATE VIEW knowledge.document_raw_facts AS
SELECT b.input_document_id, a.id, a.anchored_facts,
       encode(sha256(convert_to(a.anchored_facts::text, 'UTF8')), 'hex') AS facts_sha256
FROM knowledge.document_analysis_attempt AS a
JOIN knowledge.document_analysis_binding AS b ON b.attempt_id = a.id
WHERE a.origin_kind = 'document-facts' AND a.contract_version = 'raw-facts-v1'
  AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
  AND a.anchored_facts <> '[]'::jsonb AND b.withdrawn_at IS NULL AND starts_with(b.request_key, 'reading:');
