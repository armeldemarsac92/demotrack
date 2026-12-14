-- Hide an obsolete snapshot from the moment its replacement is accepted.
-- Independently published documents do not supersede a complete edition.
CREATE VIEW knowledge.superseded_edition AS
SELECT p.source, p.revision FROM knowledge.source_projection p
WHERE EXISTS (
    SELECT FROM ingestion.batch b
    WHERE b.source = p.source AND b.publication_scope = '' AND b.revision > p.revision
);

DO $migration$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT source, scope, revision, visible AND NOT EXISTS (
            SELECT FROM knowledge.superseded_edition old
            WHERE (old.source, old.revision) = (p.source, p.revision)
        ) AS visible FROM (%s) p
    $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass), E'; \n'));

    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.identity AS
        SELECT * FROM (%s) i WHERE NOT EXISTS (
            SELECT FROM knowledge.superseded_edition old
            WHERE (old.source, old.revision) = (i.source, i.revision)
        )
    $view$, rtrim(pg_get_viewdef('read_model.identity'::regclass), E'; \n'));
END
$migration$;

-- Supply the same batch cardinality hint on both schemas for sparse roots.
CREATE OR REPLACE FUNCTION ingestion.public_directory_observation_ids(source_batch uuid)
RETURNS TABLE(id bigint) LANGUAGE sql STABLE STRICT ROWS 10000 AS $$
    SELECT proof.id FROM ingestion.public_observation AS proof
    WHERE proof.batch_id = source_batch AND proof.kind IN ('organization', 'relationship')
$$;
