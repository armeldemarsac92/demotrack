-- Restored databases already have the edge store and its per-edition writer.
DO $migration$
BEGIN
    IF to_regclass('read_model.graph_edge') IS NOT NULL THEN
        RETURN;
    END IF;

    CREATE TABLE read_model.graph_edge (
        edge_id bigint PRIMARY KEY REFERENCES knowledge.graph_edge_key (edge_id),
        from_id uuid NOT NULL REFERENCES knowledge.identity (id),
        to_id uuid NOT NULL REFERENCES knowledge.identity (id),
        relationship_type text NOT NULL,
        fact_kind text NOT NULL,
        observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
        source text NOT NULL, revision bigint NOT NULL,
        title text, effective_from date, effective_to date,
        effective_from_precision text, effective_to_precision text, observed_on date,
        assertion_kind text NOT NULL, locator text NOT NULL, document_id bigint NOT NULL,
        FOREIGN KEY (source, revision) REFERENCES ingestion.batch (source, revision),
        FOREIGN KEY (source, document_id) REFERENCES ingestion.document (source, id)
    );
    CREATE INDEX graph_edge_source_revision_idx ON read_model.graph_edge (source, revision);
    CREATE INDEX graph_edge_from_idx ON read_model.graph_edge (from_id, edge_id);
    CREATE INDEX graph_edge_to_idx ON read_model.graph_edge (to_id, edge_id);
    CREATE INDEX graph_edge_from_type_idx ON read_model.graph_edge (from_id, relationship_type, edge_id);
    CREATE INDEX graph_edge_to_type_idx ON read_model.graph_edge (to_id, relationship_type, edge_id);
    CREATE INDEX graph_edge_position_proof_idx ON read_model.graph_edge (observation_id) WHERE fact_kind = 'position';

    CREATE VIEW read_model.graph_fact AS
    SELECT p.person_id AS from_id, p.organization_id AS to_id,
           CASE WHEN p.position_kind IN ('administrative_assignment', 'parliamentary_mandate', 'public_mandate', 'elected_mandate')
                    THEN 'HOLDS_OFFICE_AT'
                WHEN p.position_kind IN ('management', 'registered_management') THEN 'MANAGES'
                WHEN p.position_kind = 'lobbying_representative' THEN 'REPRESENTS'
                ELSE 'HOLDS_POSITION_AT' END AS relationship_type,
           'position'::text AS fact_kind, p.observation_id, p.source, p.revision, p.title,
           p.effective_from, p.effective_to, CASE WHEN p.effective_from IS NOT NULL THEN 'day' END AS effective_from_precision,
           CASE WHEN p.effective_to IS NOT NULL THEN 'day' END AS effective_to_precision,
           p.observed_on, p.assertion_kind, p.locator, p.document_id, p.external_id, batch.publication_scope
    FROM read_model.position AS p
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (p.source, p.revision)
    WHERE p.temporal_status <> 'planned';

    CREATE FUNCTION read_model.refresh_scoped_graph_edges(source_key text, revision bigint, previous_revision bigint)
    RETURNS void LANGUAGE plpgsql AS $$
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
        JOIN knowledge.graph_edge_key AS key USING (source, fact_kind, external_id, relationship_type, publication_scope)
        WHERE (fact.source, fact.revision) = (source_key, refresh_scoped_graph_edges.revision);
    END;
    $$;

    CREATE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
        SELECT EXISTS (
            SELECT FROM read_model.position AS p
            JOIN knowledge.published_revision AS published USING (source, revision)
            WHERE (p.observation_id, p.person_id, p.organization_id, p.document_id) =
                ((edge).observation_id, (edge).from_id, (edge).to_id, (edge).document_id)
              AND published.visible AND p.temporal_status <> 'planned'
              AND (published.scope = '' OR EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  WHERE (accepted.source, accepted.scope, accepted.revision) =
                      (published.source, published.scope, published.revision)))
        );
    $$;
END;
$migration$;

-- Lock in the same order as admission, before withdrawal triggers take
-- the reconciliation lock. A catalogue withdrawal must see the latest edge.
CREATE OR REPLACE FUNCTION knowledge.lock_document_analysis_withdrawal() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM revision FROM ingestion.source WHERE key = NEW.source OR key = TG_ARGV[0]
    ORDER BY key FOR NO KEY UPDATE;
    RETURN NEW;
END;
$$;

CREATE OR REPLACE TRIGGER lock_hatvp_mobility_analysis_withdrawal BEFORE INSERT ON ingestion.withdrawal
    FOR EACH ROW WHEN (NEW.source IN ('ethics', 'hatvp-mobility-opinions'))
    EXECUTE FUNCTION knowledge.lock_document_analysis_withdrawal('hatvp-mobility-opinions');

-- Revoke the edition immediately, even when another edition still has its
-- own right to keep the very same analysis. Retain the technical edge key.
CREATE FUNCTION knowledge.withdraw_opinion_capture() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    DELETE FROM read_model.graph_edge AS edge USING ingestion.batch AS batch
    WHERE batch.id = OLD.admitted_batch_id
      AND (edge.source, edge.revision) = (batch.source, batch.revision)
      AND NOT EXISTS (
          SELECT FROM knowledge.document_analysis_binding AS other
          WHERE (other.kind, other.request_key, other.admitted_batch_id) =
              (OLD.kind, OLD.request_key, batch.id)
            AND other.withdrawn_at IS NULL AND other IS DISTINCT FROM OLD);

    IF NOT EXISTS (
        SELECT FROM knowledge.document_analysis_binding AS other
        WHERE other.attempt_id = OLD.attempt_id AND other.proposal_batch_id = OLD.proposal_batch_id
          AND other.withdrawn_at IS NULL AND other IS DISTINCT FROM OLD
    ) AND EXISTS (
        SELECT FROM ingestion.batch AS batch
        WHERE batch.id = OLD.proposal_batch_id AND batch.source = OLD.kind
          AND batch.publication_scope = OLD.request_key || ':responses:' || replace(OLD.attempt_id::text, '-', '')
          AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = batch.id)
    ) THEN
        DELETE FROM ingestion.observation_withdrawal_key AS alias USING ingestion.observation AS observed
        WHERE alias.observation_id = observed.id AND observed.batch_id = OLD.proposal_batch_id
          AND observed.visibility = 'restricted';
        DELETE FROM ingestion.observation WHERE batch_id = OLD.proposal_batch_id AND visibility = 'restricted';
    END IF;
    NEW.proposal_batch_id := NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER withdraw_opinion_capture BEFORE UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.kind = 'hatvp-mobility-opinions' AND OLD.withdrawn_at IS NULL AND NEW.withdrawn_at IS NOT NULL)
    EXECUTE FUNCTION knowledge.withdraw_opinion_capture();
