-- A hearing list locates an affiliation on a page. Neither the report's
-- publication nor its filing supplies a date for the meeting.
DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.hearing AS
        %s
        UNION ALL
        SELECT l.observation_id, NULL::date
        FROM ingestion.observation_document l
        JOIN ingestion.document d ON d.id = l.document_id
        JOIN ingestion.position_observation p USING (observation_id)
        WHERE d.source = 'assemblee-hearings' AND d.analysis_input ? 'ReportPage'
          AND p.position_kind IN ('professional_affiliation', 'institutional_relations')
    $view$, rtrim(pg_get_viewdef('read_model.hearing'::regclass), E'; \n'));
END
$migration$;

ALTER TABLE knowledge.document_support DROP CONSTRAINT hearing_affiliation_only,
    ADD CONSTRAINT hearing_affiliation_only CHECK (
        source NOT IN ('senat-hearings', 'assemblee-hearings') OR withdrawn_at IS NOT NULL OR
        ((approved->>'Kind' IS NOT DISTINCT FROM 'professional_affiliation' OR
            (source = 'assemblee-hearings' AND approved->>'Kind' IS NOT DISTINCT FROM 'institutional_relations'))
            AND approved->>'StartsOn' IS NULL AND approved->>'EndsOn' IS NULL)
    );
