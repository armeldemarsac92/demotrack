-- The restored schema already retains conflicts and the original date strings.
DO $columns$
BEGIN
    IF NOT EXISTS (
        SELECT FROM pg_attribute WHERE attrelid = 'ingestion.position_observation'::regclass
          AND attname = 'temporal_conflict' AND NOT attisdropped
    ) THEN
        ALTER TABLE ingestion.position_observation ADD COLUMN temporal_conflict boolean NOT NULL DEFAULT false;
        CREATE OR REPLACE VIEW read_model.graph_position_time AS
        SELECT observation_id, temporal_conflict, NULL::text AS effective_from_raw, NULL::text AS effective_to_raw
        FROM ingestion.position_observation;
    END IF;
END
$columns$;

ALTER TABLE ingestion.position_observation ADD COLUMN elected_at date, ADD COLUMN source_status text;

-- Before v4 the Senate's position count excluded professions and rejected terms.
-- Retain it as the denominator of the first comparison after the upgrade.
INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
SELECT batch.id, 'parliamentary_mandate', coverage.observed
FROM ingestion.batch AS batch
JOIN ingestion.batch_coverage AS coverage ON coverage.batch_id = batch.id AND coverage.kind = 'position'
WHERE batch.source = 'senat' AND batch.publication_scope = ''
ON CONFLICT DO NOTHING;

-- Both restored readers check a closed list of compatible mappings. Preserve
-- their proof, digest, withdrawal and edition checks when adding the new one.
DO $compatibility$
DECLARE
    previous text := quote_literal('export_sens.sql:mandates-v3');
    versions text := quote_literal('export_sens.sql:mandates-v4') || ', ' || previous;
BEGIN
    IF to_regclass('ingestion.current_senat_agas_candidate') IS NOT NULL THEN
        EXECUTE 'CREATE OR REPLACE VIEW ingestion.current_senat_agas_candidate AS ' ||
            replace(pg_get_viewdef('ingestion.current_senat_agas_candidate'::regclass), previous, versions);
        EXECUTE replace(pg_get_functiondef('read_model.senate_biography_candidates(text[])'::regprocedure),
            previous, versions);
    END IF;
END
$compatibility$;
