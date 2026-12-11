-- Keep the identifiers of previously published source facts across replacement
-- snapshots. Only the current payloads occupy the adjacency indexes.
CREATE TABLE knowledge.graph_edge_key (
    edge_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source text NOT NULL REFERENCES ingestion.source (key),
    fact_kind text NOT NULL,
    external_id text NOT NULL,
    relationship_type text NOT NULL,
    UNIQUE (source, fact_kind, external_id, relationship_type)
);

CREATE TABLE read_model.graph_edge (
    edge_id bigint PRIMARY KEY REFERENCES knowledge.graph_edge_key (edge_id),
    from_id uuid NOT NULL REFERENCES knowledge.identity (id),
    to_id uuid NOT NULL REFERENCES knowledge.identity (id),
    relationship_type text NOT NULL,
    fact_kind text NOT NULL CHECK (fact_kind IN ('position', 'relationship')),
    observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    source text NOT NULL,
    revision bigint NOT NULL,
    title text,
    effective_from date,
    effective_to date,
    effective_from_precision text,
    effective_to_precision text,
    observed_on date,
    assertion_kind text NOT NULL,
    locator text NOT NULL,
    document_id bigint NOT NULL,
    FOREIGN KEY (source, revision) REFERENCES ingestion.batch (source, revision),
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document (source, id)
);

CREATE INDEX graph_edge_from_idx ON read_model.graph_edge (from_id, edge_id);
CREATE INDEX graph_edge_to_idx ON read_model.graph_edge (to_id, edge_id);
CREATE INDEX graph_edge_source_idx ON read_model.graph_edge (source);

-- Build the adjacency from the snapshot tables. The publication predicate below
-- checks the exact proofs, including withdrawals that arrive between projections.
CREATE VIEW read_model.graph_fact AS
SELECT fact.from_id, fact.to_id, fact.relationship_type, fact.fact_kind, fact.observation_id,
       fact.source, fact.revision, fact.title, fact.effective_from, fact.effective_to,
       coalesce(fact.effective_from_precision, CASE WHEN fact.effective_from IS NOT NULL THEN 'day' END)
           AS effective_from_precision,
       coalesce(fact.effective_to_precision, CASE WHEN fact.effective_to IS NOT NULL THEN 'day' END)
           AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, fact.document_id, proof.external_id
FROM (
    SELECT position.person_id AS from_id,
           CASE WHEN detail.position_kind = 'parliamentary_collaboration'
                THEN position.employer_person_id ELSE position.organization_id END AS to_id,
           CASE detail.position_kind
               WHEN 'administrative_assignment' THEN 'HOLDS_OFFICE_AT'
               WHEN 'parliamentary_mandate' THEN 'HOLDS_OFFICE_AT'
               WHEN 'public_mandate' THEN 'HOLDS_OFFICE_AT'
               WHEN 'elected_mandate' THEN 'HOLDS_OFFICE_AT'
               WHEN 'management' THEN 'MANAGES'
               WHEN 'registered_management' THEN 'MANAGES'
               WHEN 'lobbying_representative' THEN 'REPRESENTS'
               WHEN 'parliamentary_collaboration' THEN 'EMPLOYED_BY'
               ELSE 'HOLDS_POSITION_AT'
           END AS relationship_type,
           'position'::text AS fact_kind, position.observation_id, position.source,
           position.revision, detail.title, detail.effective_from, detail.effective_to,
           detail.effective_from_precision, detail.effective_to_precision, position.document_id
    FROM read_model.projected_position AS position
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    WHERE (detail.position_kind = 'parliamentary_collaboration' AND position.employer_person_id IS NOT NULL)
       OR (detail.position_kind <> 'parliamentary_collaboration' AND position.organization_id IS NOT NULL)
    UNION ALL
    SELECT relationship.subject_id, relationship.object_id, detail.relationship_type, 'relationship',
           relationship.observation_id, relationship.source, relationship.revision,
           NULL, NULL, NULL, NULL, NULL, relationship.document_id
    FROM read_model.projected_relationship AS relationship
    JOIN ingestion.relationship_observation AS detail ON detail.observation_id = relationship.observation_id
) AS fact
JOIN ingestion.observation AS proof ON proof.id = fact.observation_id AND proof.kind = fact.fact_kind
    AND proof.visibility = 'public'
    AND (fact.relationship_type <> 'EMPLOYED_BY' OR proof.assertion_kind = 'official_record')
JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    AND (batch.source, batch.revision, batch.document_id) = (fact.source, fact.revision, fact.document_id)
    AND batch.publication_scope = ''
JOIN knowledge.source_projection AS published
    ON (published.source, published.revision) = (batch.source, batch.revision);

CREATE FUNCTION read_model.graph_edge_is_public(edge read_model.graph_edge) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT
AS $$
BEGIN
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

    -- The fact and endpoints belong to the same snapshot. Exact proof lookups
    -- keep this work proportional to the adjacency page rather than the corpus.
    RETURN EXISTS (
        SELECT
        FROM ingestion.source AS active
        JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (active.key, active.revision)
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (active.key, active.revision)
        CROSS JOIN LATERAL (
            SELECT 1 FROM ingestion.public_observation AS proof
            WHERE (proof.id, proof.batch_id, proof.kind) = ((edge).observation_id, batch.id, (edge).fact_kind)
            LIMIT 1
        ) AS fact
        WHERE (active.key, active.revision, batch.document_id) = ((edge).source, (edge).revision, (edge).document_id)
          AND batch.publication_scope = ''
    ) AND 2 = (
        SELECT count(*)
        FROM read_model.projected_identity AS identity
        CROSS JOIN LATERAL (
            SELECT 1 FROM ingestion.public_observation AS proof
            WHERE proof.id = identity.observation_id AND proof.kind = identity.kind
              AND proof.external_id = identity.external_id
            LIMIT 1
        ) AS visible
        WHERE identity.entity_id IN ((edge).from_id, (edge).to_id)
          AND (identity.source, identity.revision, identity.document_id) =
              ((edge).source, (edge).revision, (edge).document_id)
    );
END;
$$;

CREATE FUNCTION read_model.refresh_graph_edges(source_key text) RETURNS void
LANGUAGE plpgsql
AS $$
BEGIN
    -- Share the projection writer's source lock, including the migration backfill.
    PERFORM FROM ingestion.source WHERE key = source_key FOR NO KEY UPDATE;

    DELETE FROM read_model.graph_edge WHERE source = source_key;

    INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type)
    SELECT fact.source, fact.fact_kind, fact.external_id, fact.relationship_type
    FROM read_model.graph_fact AS fact
    WHERE fact.source = source_key
    ON CONFLICT (source, fact_kind, external_id, relationship_type) DO NOTHING;

    INSERT INTO read_model.graph_edge (
        edge_id, from_id, to_id, relationship_type, fact_kind, observation_id, source, revision, title,
        effective_from, effective_to, effective_from_precision, effective_to_precision, observed_on,
        assertion_kind, locator, document_id
    )
    SELECT key.edge_id, fact.from_id, fact.to_id, fact.relationship_type, fact.fact_kind, fact.observation_id,
           fact.source, fact.revision, fact.title, fact.effective_from, fact.effective_to,
           fact.effective_from_precision, fact.effective_to_precision, fact.observed_on,
           fact.assertion_kind, fact.locator, fact.document_id
    FROM read_model.graph_fact AS fact
    JOIN LATERAL (
        SELECT stable.edge_id FROM knowledge.graph_edge_key AS stable
        WHERE (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type) =
              (fact.source, fact.fact_kind, fact.external_id, fact.relationship_type)
        LIMIT 1
    ) AS key ON true
    WHERE fact.source = source_key;
END;
$$;

SELECT read_model.refresh_graph_edges(source)
FROM (
    SELECT source FROM read_model.projected_position
    UNION
    SELECT source FROM read_model.projected_relationship
) AS projected_sources
ORDER BY source;
