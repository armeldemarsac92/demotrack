CREATE EXTENSION IF NOT EXISTS unaccent WITH SCHEMA public;

CREATE FUNCTION ingestion.position_type_label_key(label text) RETURNS text
LANGUAGE sql STABLE STRICT PARALLEL SAFE AS $$
    SELECT NULLIF(btrim(regexp_replace(lower(public.unaccent('public.unaccent', label)), '[^[:alnum:]]+', ' ', 'g')), '');
$$;

-- Imported codes and proposed labels share the same lookup key. Keep all existing codes.
UPDATE ingestion.position_type SET normalized_label = NULL;
WITH keyed AS (
    SELECT code, origin, ingestion.position_type_label_key(label) AS key FROM ingestion.position_type
), preferred AS (
    SELECT DISTINCT ON (key) code, key FROM keyed WHERE key IS NOT NULL
    ORDER BY key, CASE origin WHEN 'known' THEN 0 WHEN 'openai' THEN 1 ELSE 2 END, code COLLATE "C"
)
UPDATE ingestion.position_type AS type SET normalized_label = preferred.key
FROM preferred WHERE type.code = preferred.code;

CREATE OR REPLACE FUNCTION ingestion.register_observed_position_types(codes text[]) RETURNS void
LANGUAGE sql AS $$
    WITH missing AS (
        SELECT kind.code, label.value AS label, ingestion.position_type_label_key(label.value) AS normalized_label
        FROM unnest(codes) AS kind(code)
        CROSS JOIN LATERAL (VALUES (replace(kind.code, '_', ' '))) AS label(value)
        WHERE kind.code ~ '[^[:space:]_]' AND kind.code !~ '^openai_[0-9a-f]{64}$'
          AND NOT EXISTS (SELECT FROM ingestion.position_type AS existing WHERE existing.code = kind.code)
    ), registered AS (
        INSERT INTO ingestion.position_type (code, label, normalized_label, origin)
        SELECT code, label, normalized_label, 'observed' FROM missing
        ORDER BY normalized_label COLLATE "C", code COLLATE "C"
        ON CONFLICT DO NOTHING
        RETURNING code
    )
    INSERT INTO ingestion.position_type (code, label, origin)
    SELECT code, label, 'observed' FROM missing
    WHERE NOT EXISTS (SELECT FROM registered WHERE registered.code = missing.code)
    ORDER BY code COLLATE "C"
    ON CONFLICT (code) DO NOTHING;
$$;

CREATE INDEX position_observation_proposed_type_idx ON ingestion.position_observation (position_kind)
    WHERE position_kind ~ '^openai_[0-9a-f]{64}$';

DELETE FROM ingestion.position_type AS type WHERE type.origin = 'openai'
    AND NOT EXISTS (
        SELECT FROM ingestion.position_observation AS support
        WHERE support.position_kind = type.code AND support.position_kind ~ '^openai_[0-9a-f]{64}$'
    );

CREATE FUNCTION ingestion.lock_proposed_position_types() RETURNS void
LANGUAGE sql AS $$
    SELECT pg_advisory_xact_lock(hashtextextended('ingestion.position_type:openai', 0));
$$;

CREATE OR REPLACE FUNCTION ingestion.register_position_types_after_insert() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT FROM inserted_positions WHERE position_kind ~ '^openai_[0-9a-f]{64}$') THEN
        PERFORM ingestion.lock_proposed_position_types();
    END IF;
    PERFORM ingestion.register_observed_position_types(ARRAY(
        SELECT DISTINCT position_kind FROM inserted_positions
    ));
    RETURN NULL;
END;
$$;

CREATE FUNCTION ingestion.prune_proposed_position_types() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT FROM deleted_positions WHERE position_kind ~ '^openai_[0-9a-f]{64}$') THEN
        PERFORM ingestion.lock_proposed_position_types();
        DELETE FROM ingestion.position_type AS type
        WHERE type.origin = 'openai'
          AND type.code IN (SELECT position_kind FROM deleted_positions WHERE position_kind ~ '^openai_[0-9a-f]{64}$')
          AND NOT EXISTS (
              SELECT FROM ingestion.position_observation AS support
              WHERE support.position_kind = type.code AND support.position_kind ~ '^openai_[0-9a-f]{64}$'
          );
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER prune_proposed_position_types
AFTER DELETE ON ingestion.position_observation
REFERENCING OLD TABLE AS deleted_positions
FOR EACH STATEMENT EXECUTE FUNCTION ingestion.prune_proposed_position_types();
