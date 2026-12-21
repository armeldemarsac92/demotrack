-- Consult only prior file-level refusals when deciding whether to isolate a retry.
CREATE INDEX IF NOT EXISTS document_analysis_isolated_retry
    ON knowledge.document_analysis_attempt (reuse_key, request_sha256, batch_project_id)
    WHERE validation_outcome = 'openai-batch-rejected';
