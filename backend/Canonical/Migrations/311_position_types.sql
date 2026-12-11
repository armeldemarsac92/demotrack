CREATE TABLE ingestion.position_type (
    code text PRIMARY KEY CHECK (code ~ '[^[:space:]]'),
    label text NOT NULL CHECK (label ~ '[^[:space:]]'),
    normalized_label text UNIQUE,
    origin text NOT NULL CHECK (origin IN ('known', 'observed', 'openai'))
);

INSERT INTO ingestion.position_type (code, label, normalized_label, origin) VALUES
    ('administrative_assignment', 'Affectation administrative', 'affectation administrative', 'known'),
    ('ministerial_cabinet', 'Fonction en cabinet ministériel', 'fonction en cabinet ministeriel', 'known'),
    ('ministerial_office', 'Fonction ministérielle', 'fonction ministerielle', 'known'),
    ('parliamentary_collaboration', 'Collaboration parlementaire', 'collaboration parlementaire', 'known'),
    ('professional_affiliation', 'Affiliation professionnelle', 'affiliation professionnelle', 'known'),
    ('public_mandate', 'Mandat public', 'mandat public', 'known');

CREATE FUNCTION ingestion.register_observed_position_types(codes text[]) RETURNS void
LANGUAGE sql AS $$
    WITH missing AS (
        SELECT kind.code, replace(kind.code, '_', ' ') AS label,
               btrim(regexp_replace(lower(kind.code), '[^[:alnum:]]+', ' ', 'g')) AS normalized_label
        FROM unnest(codes) AS kind(code)
        WHERE kind.code ~ '[^[:space:]_]'
          AND NOT EXISTS (SELECT FROM ingestion.position_type AS existing WHERE existing.code = kind.code)
    ), registered AS (
        INSERT INTO ingestion.position_type (code, label, normalized_label, origin)
        SELECT code, label, normalized_label, 'observed' FROM missing
        ORDER BY normalized_label COLLATE "C", code COLLATE "C"
        ON CONFLICT DO NOTHING
        RETURNING code
    )
    -- Preserve source codes that share a label with an existing type.
    INSERT INTO ingestion.position_type (code, label, origin)
    SELECT code, label, 'observed' FROM missing
    WHERE NOT EXISTS (SELECT FROM registered WHERE registered.code = missing.code)
    ORDER BY code COLLATE "C"
    ON CONFLICT (code) DO NOTHING;
$$;

CREATE FUNCTION ingestion.register_position_types_after_insert() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM ingestion.register_observed_position_types(ARRAY(
        SELECT DISTINCT position_kind FROM inserted_positions
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER register_position_types_after_insert
AFTER INSERT ON ingestion.position_observation
REFERENCING NEW TABLE AS inserted_positions
FOR EACH STATEMENT EXECUTE FUNCTION ingestion.register_position_types_after_insert();

SELECT ingestion.register_observed_position_types(ARRAY(
    SELECT DISTINCT position_kind FROM ingestion.position_observation
));
