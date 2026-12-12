-- Re-read stored replies after adding support for French calendar dates.
WITH saved AS (
    SELECT DISTINCT ON (request.request_key) request.request_key, request.input_revision,
           request.documentary_generation, attempt.id
    FROM knowledge.enrichment_request AS request
    JOIN knowledge.document_analysis_binding AS binding
      ON (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
         (request.kind, request.request_key, request.input_revision, request.documentary_generation)
     AND binding.input_document_id = request.input_revision
    JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
    WHERE request.kind = 'jorf' AND request.outcome = 'analysis-invalid-response'
      AND request.lease_token IS NULL AND binding.withdrawn_at IS NULL
      AND attempt.status = 'response_received' AND attempt.response_json IS NOT NULL AND attempt.payload_redacted_at IS NULL
    ORDER BY request.request_key, binding.bound_at DESC, attempt.id DESC
)
UPDATE knowledge.enrichment_request AS request
SET outcome = 'openai-outcome-unknown', next_attempt_at = NULL, attempts = 0, continuation = saved.id::text
FROM saved
WHERE request.kind = 'jorf' AND request.outcome = 'analysis-invalid-response' AND request.lease_token IS NULL
  AND (request.request_key, request.input_revision, request.documentary_generation) =
      (saved.request_key, saved.input_revision, saved.documentary_generation);
