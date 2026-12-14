-- A verified speaker label is an affiliation at one hearing. Use the date
-- of its linked minutes, independently of any effective employment date.
DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.hearing AS
        %s
        UNION ALL
        SELECT p.observation_id, (d.analysis_input->'Hearing'->>'On')::date AS hearing_on
        FROM ingestion.position_observation p
        JOIN ingestion.observation_document l USING (observation_id)
        JOIN ingestion.document d ON d.id = l.document_id
        WHERE p.position_kind = 'professional_affiliation'
          AND d.source = 'senat-hearings' AND d.analysis_input ? 'Hearing'
    $view$, rtrim(pg_get_viewdef('read_model.hearing'::regclass), E'; \n'));
END
$migration$;

-- An earlier binary cannot publish these labels as ordinary job records.
ALTER TABLE knowledge.document_support ADD CONSTRAINT hearing_affiliation_only CHECK (
    source <> 'senat-hearings' OR withdrawn_at IS NOT NULL OR
    (approved->>'Kind' IS NOT DISTINCT FROM 'professional_affiliation'
        AND approved->>'StartsOn' IS NULL AND approved->>'EndsOn' IS NULL)
);
