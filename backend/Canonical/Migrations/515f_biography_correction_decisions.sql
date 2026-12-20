-- A completed reading may leave a cited correction awaiting compatible proof.
-- Its result is independent of the admission of the remaining exercises.
ALTER TABLE ingestion.biography_capture ADD COLUMN correction_fingerprint text;

CREATE TABLE knowledge.position_correction_review (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    document_id bigint NOT NULL REFERENCES ingestion.document(id),
    correction jsonb NOT NULL,
    configuration_fingerprint text NOT NULL,
    obsolete_observation_id bigint REFERENCES ingestion.position_observation(observation_id),
    -- A reason leaves the correction pending. Confirmation uses the same publication transaction.
    reason text,
    attempts uuid[] NOT NULL,
    evidence_fingerprint text NOT NULL,
    state text GENERATED ALWAYS AS (CASE WHEN reason IS NULL THEN 'confirmed' ELSE 'pending' END) STORED,
    CHECK (reason IS NOT NULL OR obsolete_observation_id IS NOT NULL)
);
CREATE INDEX position_correction_history ON knowledge.position_correction_review(document_id, configuration_fingerprint, id DESC);

CREATE FUNCTION knowledge.position_correction_evidence(document bigint)
RETURNS TABLE(attempts uuid[], fingerprint text) LANGUAGE sql STABLE AS $$
    SELECT coalesce(array_agg(id ORDER BY id), '{}'),
           encode(sha256(convert_to(coalesce(jsonb_agg(jsonb_build_array(id, anchored_facts) ORDER BY id)::text, '[]'), 'UTF8')), 'hex')
    FROM (SELECT DISTINCT a.id, a.anchored_facts
        FROM knowledge.document_analysis_binding b
        JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
        JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
        WHERE d.id = document AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
          AND a.status = 'response_received' AND a.anchored_facts IS NOT NULL
          AND a.contract_version IN ('raw-facts-v1', 'normalized-facts-v1', 'verified-positions-v1')) compatible
$$;
