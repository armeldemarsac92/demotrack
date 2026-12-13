CREATE OR REPLACE FUNCTION ingestion.require_current_hatvp_mapping() RETURNS trigger
LANGUAGE plpgsql AS $$
DECLARE
    mapping_pattern constant text := '^declarations[.]xml:v([1-9][0-9]{0,8})(?::[0-9a-f]{64})?$';
    current_mapping integer;
    incoming_mapping integer;
BEGIN
    SELECT substring(document.version FROM mapping_pattern)::integer
    INTO current_mapping
    FROM ingestion.source AS source
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (source.key, source.revision)
    JOIN ingestion.document AS document ON document.id = batch.document_id
    WHERE source.key = NEW.source;

    SELECT substring(document.version FROM mapping_pattern)::integer
    INTO incoming_mapping
    FROM ingestion.document AS document WHERE document.id = NEW.document_id;

    IF current_mapping > coalesce(incoming_mapping, 0) THEN
        RAISE EXCEPTION 'Ce collecteur utilise une version antérieure du format de lecture HATVP.'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;
