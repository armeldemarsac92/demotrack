-- A durable admission request precedes the first paid question. Existing
-- decisions already have their receipt, including decisions since withdrawn.
INSERT INTO knowledge.enrichment_request
    (kind, request_key, input_revision, priority, next_attempt_at, outcome, admission_event_id)
SELECT 'document-admission', d.id::text, d.id, 1,
       CASE WHEN accepted.batch_id IS NULL THEN statement_timestamp() END,
       CASE WHEN accepted.batch_id IS NOT NULL THEN 'admitted' END, accepted.event_id
FROM ingestion.document d
LEFT JOIN (
    SELECT DISTINCT ON (b.input_document_id) b.input_document_id, n.batch_id, journal.event_id
    FROM knowledge.document_analysis_binding b
    JOIN ingestion.nominal_decision_observation n ON n.analysis_binding_id = b.binding_id
    LEFT JOIN events.event_journal journal ON journal.import_id = n.batch_id
    WHERE n.analysis_binding_id IS NOT NULL
    ORDER BY b.input_document_id, n.observation_id
) accepted ON accepted.input_document_id = d.id
WHERE d.source = 'jorf' AND d.analysis_input ? 'Archive'
ON CONFLICT DO NOTHING;

CREATE INDEX document_admission_waiting ON knowledge.enrichment_request (input_revision)
    WHERE kind = 'document-admission' AND (next_attempt_at IS NOT NULL OR outcome = 'publication-pending');
