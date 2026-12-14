-- Legacy withdrawals can identify the entire report as an observation.
-- Include the input even before approval. A role key still retires only that role.
DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW ingestion.document_reading_restriction AS
        %s
        UNION ALL
        SELECT w.source, d.id
        FROM ingestion.withdrawal w
        JOIN ingestion.document d ON (d.source, d.external_id) = (w.source, w.external_id)
        WHERE w.source = 'assemblee-hearings' AND w.scope = 'observation'
          AND d.analysis_input ->> 'Contract' = 'document-v1'
    $view$, rtrim(pg_get_viewdef('ingestion.document_reading_restriction'::regclass), E'; \n'));
END
$migration$;

UPDATE ingestion.document SET analysis_input = NULL WHERE id IN (
    SELECT id FROM ingestion.document_reading_restriction WHERE source = 'assemblee-hearings');
