-- Search progress belongs to an enrichment lease, irrespective of the producer's
-- search phases. The existing foreign key and cursor integrity checks remain.
ALTER TABLE knowledge.parliamentary_hearing_search_progress RENAME COLUMN assembly_page TO page_token;
ALTER TABLE knowledge.parliamentary_hearing_search_progress RENAME COLUMN senate_offset TO result_offset;
ALTER TABLE knowledge.parliamentary_hearing_search_progress
    RENAME CONSTRAINT parliamentary_hearing_search_progress_senate_offset_check TO hearing_search_offset_check;
ALTER TABLE knowledge.parliamentary_hearing_search_progress
    DROP CONSTRAINT parliamentary_hearing_search_progress_kind_check,
    DROP CONSTRAINT parliamentary_hearing_search_progress_stage_check,
    ADD CHECK (btrim(kind) <> ''),
    ADD CHECK (btrim(stage) <> '');

-- Reviewed readings from any registered producer follow the same affiliation
-- contract. The legacy source constraint also protects pre-review captures.
ALTER TABLE knowledge.document_support
    ADD CONSTRAINT reviewed_hearing_affiliation_only CHECK (
        hearing_review_id IS NULL OR withdrawn_at IS NOT NULL OR (
            (approved->>'Kind' IS NOT DISTINCT FROM 'professional_affiliation' OR
             approved->>'Kind' IS NOT DISTINCT FROM 'institutional_relations') AND
            approved->>'StartsOn' IS NULL AND approved->>'EndsOn' IS NULL
        )
    );

-- Keep the restored catalogue/receipt readers and earlier qualification captures.
-- Independently reviewed minutes and page readings use the same typed proof
-- regardless of the producer. Keep just one copy of each historical hearing.
DO $$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.hearing AS
        SELECT historical.* FROM (%s) historical
        UNION
        SELECT p.observation_id, (d.analysis_input->'Hearing'->>'On')::date AS hearing_on
        FROM ingestion.position_observation p
        JOIN ingestion.observation o ON o.id = p.observation_id
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN ingestion.observation_document linked ON linked.observation_id = p.observation_id
        JOIN knowledge.document_support support ON (support.source, support.scope, support.external_id, support.document_id) =
            (b.source, b.publication_scope, o.external_id, linked.document_id)
        JOIN ingestion.document d ON (d.source, d.id) = (support.source, support.document_id)
        WHERE support.hearing_review_id IS NOT NULL AND support.withdrawn_at IS NULL
          AND o.visibility = 'public'
          AND ((d.analysis_input ? 'Hearing' AND p.position_kind = 'professional_affiliation')
            OR (d.analysis_input ? 'ReportPage' AND p.position_kind IN ('professional_affiliation', 'institutional_relations')))
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document withdrawn WHERE withdrawn.id = d.id)
    $view$, rtrim(pg_get_viewdef('read_model.hearing'::regclass), E'; \n'));
END;
$$;
