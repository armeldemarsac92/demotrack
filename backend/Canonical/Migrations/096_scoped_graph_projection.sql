-- Source snapshots keep their existing keys. Scoped fact keys also include the
-- scope so two independent editions can reuse the same record identifier.
ALTER TABLE knowledge.graph_edge_key
    ADD COLUMN publication_scope text NOT NULL DEFAULT '',
    DROP CONSTRAINT graph_edge_key_source_fact_kind_external_id_relationship_ty_key,
    ADD UNIQUE (source, fact_kind, external_id, relationship_type, publication_scope);

CREATE INDEX graph_edge_source_revision_idx ON read_model.graph_edge (source, revision);
DROP INDEX read_model.graph_edge_source_idx;

CREATE FUNCTION read_model.graph_scope_is_current(source_key text, scope_key text, revision_key bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.source_scope AS accepted
        JOIN knowledge.scope_projection AS published USING (source, scope, revision)
        WHERE (accepted.source, accepted.scope, accepted.revision) = (source_key, scope_key, revision_key)
    );
$$;

CREATE OR REPLACE VIEW read_model.graph_fact AS
SELECT fact.from_id, fact.to_id, fact.relationship_type, fact.fact_kind, fact.observation_id,
       fact.source, fact.revision, fact.title, fact.effective_from, fact.effective_to,
       coalesce(fact.effective_from_precision, CASE WHEN fact.effective_from IS NOT NULL THEN 'day' END)
           AS effective_from_precision,
       coalesce(fact.effective_to_precision, CASE WHEN fact.effective_to IS NOT NULL THEN 'day' END)
           AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, fact.document_id, proof.external_id, batch.publication_scope,
       CASE WHEN batch.source = 'hatvp-mobility-opinions' AND batch.publication_scope <> '' AND fact.fact_kind = 'position'
            -- Migration 095 records the successor key on earlier mobility positions.
            -- Keep the observed key available for the original proof.
            THEN coalesce((
                SELECT alias.external_id FROM ingestion.observation_withdrawal_key AS alias
                WHERE alias.observation_id = proof.id AND alias.scope = 'observation' AND alias.carry_forward
                ORDER BY alias.external_id
                LIMIT 1
            ), proof.external_id)
            ELSE proof.external_id END AS edge_external_id
FROM (
    SELECT position.person_id AS from_id,
           CASE WHEN detail.position_kind = 'parliamentary_collaboration' AND position.employer_person_id IS NOT NULL
                THEN position.employer_person_id ELSE position.organization_id END AS to_id,
           CASE detail.position_kind
               WHEN 'administrative_assignment' THEN 'HOLDS_OFFICE_AT'
               WHEN 'parliamentary_mandate' THEN 'HOLDS_OFFICE_AT'
               WHEN 'public_mandate' THEN 'HOLDS_OFFICE_AT'
               WHEN 'elected_mandate' THEN 'HOLDS_OFFICE_AT'
               WHEN 'management' THEN 'MANAGES'
               WHEN 'registered_management' THEN 'MANAGES'
               WHEN 'lobbying_representative' THEN 'REPRESENTS'
               WHEN 'parliamentary_collaboration' THEN
                   CASE WHEN position.employer_person_id IS NOT NULL THEN 'EMPLOYED_BY' ELSE 'HOLDS_POSITION_AT' END
               ELSE 'HOLDS_POSITION_AT'
           END AS relationship_type,
           'position'::text AS fact_kind, position.observation_id, position.source,
           position.revision, detail.title, detail.effective_from, detail.effective_to,
           detail.effective_from_precision, detail.effective_to_precision, position.document_id
    FROM read_model.projected_position AS position
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    WHERE (detail.position_kind = 'parliamentary_collaboration' AND position.employer_person_id IS NOT NULL)
       -- A mobility opinion can document collaboration with an institution without naming an individual employer.
       OR (position.organization_id IS NOT NULL
           AND (detail.position_kind <> 'parliamentary_collaboration' OR position.source = 'hatvp-mobility-opinions'))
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
WHERE CASE WHEN batch.publication_scope <> '' THEN
    read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
ELSE EXISTS (
    SELECT FROM knowledge.source_projection AS published
    WHERE (published.source, published.revision) = (batch.source, batch.revision)
) END;

CREATE OR REPLACE FUNCTION read_model.graph_edge_is_public(edge read_model.graph_edge) RETURNS boolean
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
          ELSE EXISTS (
              SELECT FROM ingestion.source AS active
              JOIN knowledge.source_projection AS published
                  ON (published.source, published.revision) = (active.key, active.revision)
              WHERE (active.key, active.revision) = (batch.source, batch.revision)
          ) END
          AND 2 = (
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
          )
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.refresh_source_graph_edges(source_key text) RETURNS void
LANGUAGE plpgsql
AS $$
BEGIN
    -- Share the projection writer's source lock, including the migration backfill.
    PERFORM FROM ingestion.source WHERE key = source_key FOR NO KEY UPDATE;

    DELETE FROM read_model.graph_edge AS edge
    USING ingestion.batch AS batch
    WHERE (batch.source, batch.revision) = (edge.source, edge.revision)
      AND edge.source = source_key AND batch.publication_scope = '';

    INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type)
    SELECT fact.source, fact.fact_kind, fact.external_id, fact.relationship_type
    FROM read_model.graph_fact AS fact
    WHERE fact.source = source_key AND fact.publication_scope = ''
    ON CONFLICT (source, fact_kind, external_id, relationship_type, publication_scope) DO NOTHING;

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
          AND stable.publication_scope = ''
        LIMIT 1
    ) AS key ON true
    WHERE fact.source = source_key AND fact.publication_scope = '';
END;
$$;

CREATE OR REPLACE FUNCTION read_model.refresh_declared_employment_graph_keys() RETURNS void
LANGUAGE sql AS $$
    -- Reserve keys on the HATVP projection. A parliamentary refresh can resolve an
    -- additional employer without writing to the HATVP source while holding the cross-source lock.
    INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type)
    SELECT 'hatvp', 'position', position.external_id, 'DECLARED_EMPLOYED_BY'
    FROM read_model.projected_position AS position
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    WHERE position.source = 'hatvp' AND detail.position_kind = 'professional'
      AND position.organization_id IS NOT NULL AND detail.effective_from IS NOT NULL AND detail.effective_to IS NOT NULL
    ON CONFLICT (source, fact_kind, external_id, relationship_type, publication_scope) DO NOTHING;
$$;

CREATE OR REPLACE VIEW read_model.declared_employment_graph_edge AS
SELECT key.edge_id, employment.person_id AS from_id, employment.employer_person_id AS to_id,
       key.relationship_type, key.fact_kind, employment.observation_id, position.source, position.revision,
       detail.title, employment.started_on AS effective_from, employment.ended_on AS effective_to,
       employment.started_precision AS effective_from_precision, employment.ended_precision AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, position.document_id
FROM read_model.declared_parliamentary_employment AS employment
JOIN read_model.projected_position AS position ON position.observation_id = employment.observation_id AND position.source = 'hatvp'
JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
JOIN ingestion.observation AS proof ON proof.id = position.observation_id AND proof.assertion_kind = 'declaration'
JOIN knowledge.graph_edge_key AS key ON (key.source, key.fact_kind, key.external_id, key.relationship_type) =
    (position.source, 'position', position.external_id, 'DECLARED_EMPLOYED_BY')
    AND key.publication_scope = '';

CREATE FUNCTION read_model.refresh_scoped_graph_edges(source_key text, revision bigint, previous_revision bigint)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    scoped_batch ingestion.batch%ROWTYPE;
BEGIN
    PERFORM FROM ingestion.source WHERE key = source_key FOR NO KEY UPDATE;

    SELECT batch.* INTO scoped_batch
    FROM ingestion.batch AS batch
    WHERE (batch.source, batch.revision) = (source_key, refresh_scoped_graph_edges.revision)
      AND batch.publication_scope <> ''
      AND EXISTS (
          SELECT FROM knowledge.scope_projection AS projection
          WHERE (projection.source, projection.scope, projection.revision) =
                (batch.source, batch.publication_scope, batch.revision)
      );
    IF NOT FOUND THEN
        RETURN;
    END IF;

    DELETE FROM read_model.graph_edge AS edge
    USING ingestion.batch AS batch
    WHERE (edge.source, edge.revision) = (batch.source, batch.revision)
      AND (batch.source, batch.publication_scope) = (source_key, scoped_batch.publication_scope)
      AND batch.revision IN (previous_revision, scoped_batch.revision);

    IF NOT read_model.graph_scope_is_current(scoped_batch.source, scoped_batch.publication_scope, scoped_batch.revision) THEN
        RETURN;
    END IF;

    -- Read only the observations from this edition. The graph fact lookup uses
    -- their primary keys even when the source has many other projected scopes.
    INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type, publication_scope)
    SELECT fact.source, fact.fact_kind, fact.edge_external_id, fact.relationship_type, fact.publication_scope
    FROM ingestion.observation AS observation
    CROSS JOIN LATERAL (
        SELECT fact.* FROM read_model.graph_fact AS fact
        WHERE fact.observation_id = observation.id AND (fact.source, fact.revision) =
              (scoped_batch.source, scoped_batch.revision)
        LIMIT 1
    ) AS fact
    WHERE observation.batch_id = scoped_batch.id AND observation.kind IN ('position', 'relationship')
    ON CONFLICT (source, fact_kind, external_id, relationship_type, publication_scope) DO NOTHING;

    INSERT INTO read_model.graph_edge (
        edge_id, from_id, to_id, relationship_type, fact_kind, observation_id, source, revision, title,
        effective_from, effective_to, effective_from_precision, effective_to_precision, observed_on,
        assertion_kind, locator, document_id
    )
    SELECT DISTINCT ON (key.edge_id) key.edge_id, fact.from_id, fact.to_id, fact.relationship_type, fact.fact_kind, fact.observation_id,
           fact.source, fact.revision, fact.title, fact.effective_from, fact.effective_to, fact.effective_from_precision,
           fact.effective_to_precision, fact.observed_on, fact.assertion_kind, fact.locator, fact.document_id
    FROM ingestion.observation AS observation
    CROSS JOIN LATERAL (
        SELECT fact.* FROM read_model.graph_fact AS fact
        WHERE fact.observation_id = observation.id AND (fact.source, fact.revision) =
              (scoped_batch.source, scoped_batch.revision)
        LIMIT 1
    ) AS fact
    JOIN knowledge.graph_edge_key AS key
      ON (key.source, key.fact_kind, key.external_id, key.relationship_type, key.publication_scope) =
         (fact.source, fact.fact_kind, fact.edge_external_id, fact.relationship_type, fact.publication_scope)
    WHERE observation.batch_id = scoped_batch.id AND observation.kind IN ('position', 'relationship')
    ORDER BY key.edge_id, observation.id;
END;
$$;

SELECT read_model.refresh_scoped_graph_edges(batch.source, batch.revision, 0)
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS published USING (source, scope, revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
WHERE EXISTS (
    SELECT FROM ingestion.observation AS observation
    WHERE observation.batch_id = batch.id AND observation.kind IN ('position', 'relationship')
)
ORDER BY batch.source, batch.revision;
