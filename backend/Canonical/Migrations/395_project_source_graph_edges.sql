-- Retain the publication rules of each schema, including the latest
-- accepted edition and the linked proofs of both endpoints.
DO $migration$
BEGIN
    IF to_regprocedure('read_model.graph_edge_is_public(read_model.graph_edge)') IS NOT NULL THEN
        CREATE OR REPLACE FUNCTION read_model.graph_edge_is_public(edge read_model.graph_edge)
        RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
        BEGIN
            -- The restored public_observation checks linked documents only in
            -- document scopes. A whole-source position and its endpoints may have
            -- their own proof as well, including parliamentary collaborations.
            IF EXISTS (
                SELECT FROM (
                    SELECT (edge).observation_id
                    UNION ALL
                    SELECT endpoint.observation_id FROM read_model.projected_identity AS endpoint
                    WHERE endpoint.entity_id IN ((edge).from_id, (edge).to_id)
                      AND (endpoint.source, endpoint.revision) = ((edge).source, (edge).revision)
                ) AS proof
                JOIN ingestion.observation_document AS linked USING (observation_id)
                JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
            ) THEN
                RETURN false;
            END IF;

            IF (edge).relationship_type = 'EMPLOYED_BY' THEN
                RETURN (edge).assertion_kind = 'official_record' AND EXISTS (
                    SELECT FROM (
                        SELECT observation_id FROM ingestion.public_parliamentary_collaboration AS role
                        WHERE role.observation_id = (edge).observation_id
                          AND (role.person_id, role.employer_person_id) = ((edge).from_id, (edge).to_id)
                          AND (role.source, role.revision, role.document_id) = ((edge).source, (edge).revision, (edge).document_id)
                        LIMIT 1
                    ) AS collaboration
                );
            END IF;

            -- The fact and endpoints have exact proofs in the same edition. Check the
            -- latest acceptance here so superseded editions disappear before projection.
            RETURN EXISTS (
                SELECT
                FROM ingestion.batch AS batch
                CROSS JOIN LATERAL (
                    SELECT 1 FROM ingestion.public_observation AS proof
                    WHERE (proof.id, proof.batch_id, proof.kind) = ((edge).observation_id, batch.id, (edge).fact_kind)
                    LIMIT 1
                ) AS fact
                WHERE (batch.source, batch.revision, batch.document_id) = ((edge).source, (edge).revision, (edge).document_id)
                  AND CASE WHEN batch.publication_scope <> '' THEN
                      read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
                  ELSE read_model.source_edition_is_current(batch.source, batch.revision) END
                  AND CASE WHEN batch.publication_scope <> '' THEN
                      (edge).from_id <> (edge).to_id
                      AND read_model.batch_identity_is_public((edge).from_id, batch.id)
                      AND read_model.batch_identity_is_public((edge).to_id, batch.id)
                  ELSE 2 = (
                      SELECT count(*)
                      FROM read_model.projected_identity AS identity
                      CROSS JOIN LATERAL (
                          SELECT 1 FROM ingestion.public_observation AS proof
                          WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id) =
                              (identity.observation_id, batch.id, identity.kind, identity.external_id)
                          LIMIT 1
                      ) AS visible
                      WHERE identity.entity_id IN ((edge).from_id, (edge).to_id)
                        AND (identity.source, identity.revision, identity.document_id) =
                            (batch.source, batch.revision, batch.document_id)
                  ) END
            );
        END;
        $$;
        RETURN;
    END IF;

    CREATE OR REPLACE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
        SELECT EXISTS (
            SELECT FROM read_model.position AS p
            JOIN knowledge.published_revision AS published USING (source, revision)
            WHERE (p.observation_id, p.person_id, p.organization_id, p.document_id) =
                ((edge).observation_id, (edge).from_id, (edge).to_id, (edge).document_id)
              AND published.visible AND p.temporal_status <> 'planned'
              AND CASE WHEN published.scope = '' THEN published.revision = (
                  SELECT latest.revision FROM ingestion.batch AS latest
                  WHERE latest.source = published.source AND latest.publication_scope = ''
                  ORDER BY latest.revision DESC LIMIT 1
              ) ELSE EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  WHERE (accepted.source, accepted.scope, accepted.revision) =
                      (published.source, published.scope, published.revision)) END
        );
    $$;

    -- Resolve the complete stable key after selecting the current facts.
    -- An empty key table at plan time must not reverse this join.
    CREATE OR REPLACE FUNCTION read_model.refresh_scoped_graph_edges(source_key text, revision bigint, previous_revision bigint)
    RETURNS void LANGUAGE plpgsql SET jit = off AS $$
    BEGIN
        DELETE FROM read_model.graph_edge AS edge
        WHERE edge.source = source_key AND edge.revision IN (previous_revision, refresh_scoped_graph_edges.revision);

        INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type, publication_scope)
        SELECT fact.source, fact.fact_kind, fact.external_id, fact.relationship_type, fact.publication_scope
        FROM read_model.graph_fact AS fact
        WHERE (fact.source, fact.revision) = (source_key, refresh_scoped_graph_edges.revision)
        ON CONFLICT DO NOTHING;

        INSERT INTO read_model.graph_edge
        SELECT key.edge_id, fact.from_id, fact.to_id, fact.relationship_type, fact.fact_kind,
               fact.observation_id, fact.source, fact.revision, fact.title, fact.effective_from, fact.effective_to,
               fact.effective_from_precision, fact.effective_to_precision, fact.observed_on, fact.assertion_kind,
               fact.locator, fact.document_id
        FROM read_model.graph_fact AS fact
        JOIN LATERAL (
            SELECT stable.edge_id FROM knowledge.graph_edge_key AS stable
            WHERE (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type, stable.publication_scope)
                = (fact.source, fact.fact_kind, fact.external_id, fact.relationship_type, fact.publication_scope)
            LIMIT 1
        ) AS key ON true
        WHERE (fact.source, fact.revision) = (source_key, refresh_scoped_graph_edges.revision);
    END;
    $$;

    CREATE FUNCTION read_model.refresh_source_graph_edges(source_key text)
    RETURNS void LANGUAGE sql AS $$
        DELETE FROM read_model.graph_edge AS edge
        USING ingestion.batch AS batch, knowledge.source_projection AS current
        WHERE edge.source = source_key AND current.source = edge.source
          AND (batch.source, batch.revision) = (edge.source, edge.revision)
          AND batch.publication_scope = '' AND edge.revision <> current.revision;

        SELECT read_model.refresh_scoped_graph_edges(source_key, current.revision, NULL)
        FROM knowledge.source_projection AS current WHERE current.source = source_key;
    $$;
END;
$migration$;

DO $migration$
DECLARE
    missing_source text;
BEGIN
    -- Before this migration a whole edition could have been projected
    -- without any edges. Leave populated editions and all document scopes alone.
    FOR missing_source IN
        SELECT p.source
        FROM knowledge.source_projection AS p
        WHERE EXISTS (
            SELECT FROM read_model.projected_position AS role
            WHERE (role.source, role.revision) = (p.source, p.revision))
          AND NOT EXISTS (
            SELECT FROM read_model.graph_edge AS edge
            WHERE (edge.source, edge.revision) = (p.source, p.revision))
        ORDER BY p.source
    LOOP
        PERFORM FROM ingestion.source WHERE key = missing_source FOR NO KEY UPDATE;
        PERFORM read_model.refresh_source_graph_edges(missing_source)
        FROM knowledge.source_projection AS current
        WHERE current.source = missing_source AND NOT EXISTS (
            SELECT FROM read_model.graph_edge AS edge
            WHERE (edge.source, edge.revision) = (current.source, current.revision));
    END LOOP;
END;
$migration$;
