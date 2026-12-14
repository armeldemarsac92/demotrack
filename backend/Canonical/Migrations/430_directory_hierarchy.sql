ALTER TABLE ingestion.organization_observation
    ADD COLUMN IF NOT EXISTS acronym text,
    ADD COLUMN mission text,
    ADD COLUMN website text;

-- The restored schema already projects relationships into the graph.
DO $migration$
BEGIN
    IF to_regclass('read_model.declared_employment_graph_edge') IS NOT NULL THEN
        RETURN;
    END IF;

    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.graph_fact AS
        %s
        UNION ALL
        SELECT r.subject_id, r.object_id, detail.relationship_type, 'relationship',
               r.observation_id, r.source, r.revision, NULL, NULL, NULL, NULL, NULL,
               proof.observed_on, proof.assertion_kind, proof.locator, r.document_id,
               r.external_id, batch.publication_scope
        FROM read_model.projected_relationship r
        JOIN ingestion.relationship_observation detail USING (observation_id)
        JOIN ingestion.observation proof ON proof.id = r.observation_id AND proof.visibility = 'public'
        JOIN ingestion.batch batch ON batch.id = proof.batch_id
    $view$, rtrim(pg_get_viewdef('read_model.graph_fact'::regclass), E'; \n'));

    CREATE OR REPLACE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
    RETURNS boolean LANGUAGE sql STABLE STRICT COST 5000 AS $$
        SELECT EXISTS (
            SELECT FROM knowledge.published_revision AS published
            WHERE (published.source, published.revision) = ((edge).source, (edge).revision)
              AND published.visible
              AND CASE WHEN published.scope = '' THEN published.revision = (
                  SELECT latest.revision FROM ingestion.batch AS latest
                  WHERE latest.source = published.source AND latest.publication_scope = ''
                  ORDER BY latest.revision DESC LIMIT 1
              ) ELSE EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  WHERE (accepted.source, accepted.scope, accepted.revision) =
                      (published.source, published.scope, published.revision)) END
              AND CASE WHEN (edge).fact_kind = 'relationship' THEN EXISTS (
                  SELECT FROM read_model.relationship r
                  WHERE (r.observation_id, r.subject_id, r.object_id, r.document_id) =
                      ((edge).observation_id, (edge).from_id, (edge).to_id, (edge).document_id)
              ) ELSE EXISTS (
                  SELECT FROM read_model.supported_position p
                  WHERE (p.observation_id, p.person_id, p.organization_id, p.document_id) =
                      ((edge).observation_id, (edge).from_id, (edge).to_id, (edge).document_id)
                    AND p.temporal_status <> 'planned'
              ) END
        );
    $$;
END
$migration$;
