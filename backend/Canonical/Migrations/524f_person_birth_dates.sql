-- Keep this private attribute off public projections, event payloads and identity keys.
-- An absent row means that the observation supplies no usable date.
CREATE TABLE ingestion.person_birth_date (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.person_observation(observation_id) ON DELETE CASCADE,
    value date NOT NULL,
    precision text NOT NULL CHECK (precision IN ('year', 'month', 'day')),
    locator text NOT NULL CHECK (btrim(locator) <> ''),
    CHECK (precision = 'day' OR extract(day FROM value) = 1),
    CHECK (precision <> 'year' OR extract(month FROM value) = 1)
);

-- Preserve the existing Senate readers when the same structured register is
-- remapped with a date of birth. These objects exist only in the extended schema.
DO $compatibility$
DECLARE
    previous text := quote_literal('export_sens.sql:mandates-v4');
    versions text := previous || ', ' || quote_literal('export_sens.sql:mandates-v5');
BEGIN
    IF to_regclass('ingestion.current_senat_agas_candidate') IS NOT NULL THEN
        EXECUTE 'CREATE OR REPLACE VIEW ingestion.current_senat_agas_candidate AS ' ||
            replace(pg_get_viewdef('ingestion.current_senat_agas_candidate'::regclass), previous, versions);
    END IF;
    IF to_regprocedure('read_model.senate_biography_candidates(text[])') IS NOT NULL THEN
        EXECUTE replace(pg_get_functiondef('read_model.senate_biography_candidates(text[])'::regprocedure),
            previous, versions);
    END IF;
END
$compatibility$;
