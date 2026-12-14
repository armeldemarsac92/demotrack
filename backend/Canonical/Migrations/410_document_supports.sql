-- Keep the independently approved evidence across changes in extraction and conversion.
-- Only this proof's public fields are carried forward. The model's other output stays private.
CREATE TABLE knowledge.document_support (
    external_id text PRIMARY KEY,
    source text NOT NULL,
    scope text NOT NULL CHECK (starts_with(scope, 'reading:')),
    fact_key text NOT NULL,
    person_key text NOT NULL,
    organization_key text NOT NULL,
    document_id bigint NOT NULL,
    attempt_id uuid NOT NULL REFERENCES knowledge.document_analysis_attempt(id),
    facts_sha256 text NOT NULL,
    ordinal integer NOT NULL CHECK (ordinal > 0),
    aliases text[] NOT NULL,
    approved jsonb,
    admitted_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
    withdrawn_at timestamptz,
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document(source, id),
    UNIQUE (document_id, fact_key),
    CHECK ((approved IS NULL) = (withdrawn_at IS NOT NULL))
);
CREATE INDEX document_support_scope_idx ON knowledge.document_support (source, scope, fact_key)
    WHERE withdrawn_at IS NULL;

-- Only the new qualification scopes can join the previously published revisions.
DO $$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.published_revision AS
        SELECT p.source, p.scope, p.revision, p.visible OR CASE
            WHEN starts_with(p.scope, 'reading:') AND starts_with(current_database(), 'demotrack_qualification_')
            THEN EXISTS (
                SELECT FROM knowledge.document_support s
                JOIN ingestion.batch b ON (b.source, b.publication_scope) = (s.source, s.scope)
                JOIN ingestion.observation o ON (o.batch_id, o.external_id) = (b.id, s.external_id)
                WHERE (s.source, s.scope, b.revision) = (p.source, p.scope, p.revision)
                  AND s.withdrawn_at IS NULL AND o.visibility = 'public')
            ELSE false END AS visible
        FROM (%s) AS p
        $view$, rtrim(pg_get_viewdef('knowledge.published_revision'::regclass, true), ';'));
END;
$$;

-- Every position keeps its original document. Participants use a surviving support from
-- the same batch, never a document first seen in a later edition.
CREATE FUNCTION knowledge.link_document_proofs(import_id uuid) RETURNS void LANGUAGE sql AS $$
    WITH proofs AS (
        SELECT DISTINCT ON (k.key) k.key, s.document_id
        FROM ingestion.observation AS role
        JOIN knowledge.document_support AS s ON s.external_id = role.external_id
        CROSS JOIN LATERAL unnest(ARRAY[s.external_id, s.person_key, s.organization_key]) AS k(key)
        WHERE role.batch_id = import_id AND role.visibility = 'public' AND s.withdrawn_at IS NULL
        ORDER BY k.key, s.admitted_at, s.external_id
    ), links AS MATERIALIZED (
        SELECT o.id, p.document_id FROM ingestion.observation AS o
        LEFT JOIN proofs p ON p.key = o.external_id
        WHERE o.batch_id = import_id AND o.visibility = 'public'
    ), linked AS (
        INSERT INTO ingestion.observation_document AS old (observation_id, document_id)
        SELECT id, document_id FROM links WHERE document_id IS NOT NULL
        ON CONFLICT (observation_id) DO UPDATE SET document_id = EXCLUDED.document_id
        WHERE old.document_id <> EXCLUDED.document_id
    )
    UPDATE ingestion.observation AS o SET visibility = 'restricted'
    FROM links WHERE o.id = links.id AND links.document_id IS NULL;
$$;

CREATE FUNCTION knowledge.restrict_document_support() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected uuid;
BEGIN
    FOR affected IN
        WITH revoked AS (
            UPDATE ingestion.observation AS o SET visibility = 'restricted'
            FROM retired r JOIN original a USING (external_id)
            JOIN ingestion.batch b ON (b.source, b.publication_scope) = (r.source, r.scope)
            WHERE a.withdrawn_at IS NULL AND r.withdrawn_at IS NOT NULL
              AND (o.batch_id, o.external_id) = (b.id, r.external_id)
            RETURNING b.id
        )
        SELECT DISTINCT id FROM revoked
    LOOP
        PERFORM knowledge.link_document_proofs(affected);
    END LOOP;
    RETURN NULL;
END;
$$;

CREATE TRIGGER restrict_document_support AFTER UPDATE ON knowledge.document_support
    REFERENCING OLD TABLE AS original NEW TABLE AS retired
    FOR EACH STATEMENT EXECUTE FUNCTION knowledge.restrict_document_support();

CREATE FUNCTION knowledge.retire_document_supports() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_TABLE_NAME = 'document_analysis_binding' THEN
        UPDATE knowledge.document_support SET withdrawn_at = transaction_timestamp(), approved = NULL
        WHERE (document_id, attempt_id) = (NEW.input_document_id, NEW.attempt_id) AND withdrawn_at IS NULL;
    ELSE
        UPDATE knowledge.document_support AS s SET withdrawn_at = transaction_timestamp(), approved = NULL
        WHERE s.source = NEW.source AND s.withdrawn_at IS NULL AND
              (NEW.external_id IN (s.external_id, s.fact_key, s.person_key, s.organization_key)
                  OR NEW.external_id = ANY(s.aliases));
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER retire_bound_supports AFTER UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL AND starts_with(NEW.request_key, 'reading:'))
    EXECUTE FUNCTION knowledge.retire_document_supports();
CREATE TRIGGER retire_observed_supports AFTER INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.scope = 'observation') EXECUTE FUNCTION knowledge.retire_document_supports();

-- Keep all the evidence addressable while presenting a single conclusion.
CREATE VIEW read_model.secondary_document_position AS
SELECT other.id AS observation_id, first_proof.id AS primary_observation_id
FROM knowledge.document_support AS s
JOIN knowledge.scope_projection AS p ON (p.source, p.scope) = (s.source, s.scope)
JOIN ingestion.batch AS b ON (b.source, b.revision) = (p.source, p.revision)
JOIN ingestion.observation AS other ON (other.batch_id, other.external_id) = (b.id, s.external_id)
CROSS JOIN LATERAL (
    SELECT o.id FROM knowledge.document_support AS peer
    JOIN ingestion.observation AS o ON (o.batch_id, o.external_id) = (b.id, peer.external_id)
    WHERE (peer.source, peer.scope, peer.fact_key) = (s.source, s.scope, s.fact_key)
      AND peer.withdrawn_at IS NULL AND o.visibility = 'public'
    ORDER BY peer.admitted_at, peer.external_id LIMIT 1
) AS first_proof
WHERE s.withdrawn_at IS NULL AND other.visibility = 'public' AND other.id <> first_proof.id;

-- Keep the physical evidence available to the graph writer and the permalink lookup.
-- Both the present reader and the previous release query the same two public views.
ALTER VIEW read_model.position RENAME TO supported_position;
CREATE VIEW read_model.position AS
SELECT p.* FROM read_model.supported_position p
WHERE NOT EXISTS (SELECT FROM read_model.secondary_document_position s WHERE s.observation_id = p.observation_id);

DO $$
DECLARE
    visibility text := pg_get_functiondef('read_model.ordinary_graph_edge_is_public(read_model.graph_edge)'::regprocedure);
BEGIN
    -- On the short schema this proof lookup uses the position view directly.
    IF strpos(visibility, 'FROM read_model.position AS p') > 0 THEN
        EXECUTE replace(visibility, 'FROM read_model.position AS p', 'FROM read_model.supported_position AS p');
    END IF;
    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.graph_relation AS
        SELECT e.* FROM (%s) AS e
        WHERE NOT EXISTS (SELECT FROM read_model.secondary_document_position s
                          WHERE e.fact_kind = 'position' AND s.observation_id = e.observation_id)
    $view$, rtrim(pg_get_viewdef('read_model.graph_relation'::regclass, true), ';'));
END;
$$;

CREATE OR REPLACE FUNCTION read_model.graph_position_supports(requested bigint, main_id bigint, origin uuid, root_id uuid, root_kind text)
RETURNS TABLE(edge_id bigint, observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 AS $$
BEGIN
    RETURN QUERY
    SELECT e.edge_id, e.observation_id
    FROM read_model.mandate_identity AS pair
    JOIN read_model.graph_edge AS e ON e.observation_id = pair.decision_observation_id AND e.fact_kind = 'position'
    WHERE pair.claim_observation_id = main_id AND pair.same_episode AND read_model.ordinary_graph_edge_is_public(e);

    RETURN QUERY
    SELECT e.edge_id, e.observation_id
    FROM read_model.secondary_document_position AS s
    JOIN read_model.graph_edge AS e ON e.observation_id = s.observation_id AND e.fact_kind = 'position'
    WHERE s.primary_observation_id = main_id AND read_model.ordinary_graph_edge_is_public(e);

    IF to_regclass('read_model.consolidated_graph_position') IS NULL THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT e.edge_id, e.observation_id
    FROM (
        SELECT pair.supporting_edge_id
        FROM read_model.consolidated_graph_position AS pair
        WHERE (pair.primary_edge_id, pair.canonical_id) = (requested, origin)
          AND NOT pair.organization_position_only
          AND CASE WHEN root_kind = 'person' THEN pair.canonical_id ELSE pair.organization_anchor_id END = root_id
        UNION ALL
        SELECT pair.supporting_edge_id
        FROM read_model.current_dated_official_position_fact AS pair
        WHERE (pair.primary_edge_id, pair.primary_observation_id) = (requested, main_id)
          AND CASE WHEN root_kind = 'person' THEN EXISTS (
                  SELECT FROM read_model.graph_incidence(root_id, root_kind, 0) AS scope
                  WHERE pair.canonical_id = ANY(scope.members) AND pair.alias_id = ANY(scope.members)
              ) ELSE root_id IN (pair.organization_anchor_id, pair.organization_alias_id) OR EXISTS (
                  SELECT FROM read_model.equivalent_organization_members(root_id) AS member(id)
                  WHERE member.id IN (pair.organization_anchor_id, pair.organization_alias_id)
              ) END
    ) AS support
    JOIN read_model.graph_edge AS e ON e.edge_id = support.supporting_edge_id
    WHERE read_model.ordinary_graph_edge_is_public(e);
END;
$$;
