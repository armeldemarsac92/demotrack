-- Projection already refreshes native and scoped graph edges directly. The
-- restored wrapper and its full-source-only key allocator have no callers.
DROP FUNCTION IF EXISTS read_model.refresh_graph_edges(text);
DROP FUNCTION IF EXISTS read_model.refresh_declared_employment_graph_keys();

-- Reserve the stable key of each candidate in its own edition scope. An old
-- collective proof and a reviewed fragment keep separate permalinks.
CREATE FUNCTION read_model.refresh_declared_employment_graph_keys(import_id uuid)
RETURNS void LANGUAGE sql VOLATILE STRICT AS $$
    INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type, publication_scope)
    SELECT batch.source, 'position', proof.external_id, 'DECLARED_EMPLOYED_BY', batch.publication_scope
    FROM ingestion.batch AS batch
    JOIN ingestion.position_observation AS detail ON detail.batch_id = batch.id
    JOIN ingestion.observation AS proof ON proof.id = detail.observation_id AND proof.assertion_kind = 'declaration'
    WHERE batch.id = import_id AND batch.source = 'hatvp'
      AND (batch.publication_scope = '' OR starts_with(batch.publication_scope, 'reading:'))
      AND detail.position_kind = 'professional' AND read_model.parliamentary_job(detail.title)
      AND detail.organization_key IS NOT NULL
    ON CONFLICT (source, fact_kind, external_id, relationship_type, publication_scope) DO NOTHING;
$$;

SELECT FROM ingestion.source WHERE key = 'hatvp' FOR NO KEY UPDATE;
SELECT read_model.refresh_declared_employment_graph_keys(batch.id)
FROM knowledge.maintained_batch AS batch
WHERE batch.source = 'hatvp' AND (batch.scope = '' OR starts_with(batch.scope, 'reading:'));

CREATE OR REPLACE VIEW read_model.declared_employment_graph_edge AS
SELECT key.edge_id, employment.person_id AS from_id, employment.employer_person_id AS to_id,
       key.relationship_type, key.fact_kind, employment.observation_id, batch.source, batch.revision,
       detail.title, employment.started_on AS effective_from, employment.ended_on AS effective_to,
       employment.started_precision AS effective_from_precision, employment.ended_precision AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, proof.document_id
FROM read_model.declared_parliamentary_employment AS employment
JOIN ingestion.position_observation AS detail ON detail.observation_id = employment.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id AND batch.source = 'hatvp'
CROSS JOIN LATERAL (
    SELECT external_id, observed_on, assertion_kind, locator, document_id
    FROM read_model.graph_proof_document
    WHERE id = employment.observation_id AND assertion_kind = 'declaration'
    LIMIT 1
) AS proof
JOIN knowledge.graph_edge_key AS key
    ON (key.source, key.fact_kind, key.external_id, key.relationship_type, key.publication_scope)
       = (batch.source, 'position', proof.external_id, 'DECLARED_EMPLOYED_BY', batch.publication_scope);

CREATE OR REPLACE FUNCTION read_model.graph_related_edges(member_id uuid, outgoing boolean, after_id bigint, requested_type text)
RETURNS TABLE(edge_id bigint, from_id uuid, to_id uuid, relationship_type text, fact_kind text,
              observation_id bigint, effective_from date, effective_to date, effective_to_precision text, observed_on date)
LANGUAGE plpgsql STABLE STRICT ROWS 2 AS $$
DECLARE
    candidates bigint[];
BEGIN
    IF requested_type IN ('', 'REGISTERED_UNDER') AND EXISTS (
        SELECT FROM knowledge.organization_registration AS edge
        WHERE edge.edge_id > after_id AND (CASE WHEN outgoing THEN edge.organization_id ELSE edge.legal_unit_id END) = member_id
    ) THEN
        RETURN QUERY
        SELECT e.edge_id, e.organization_id, e.legal_unit_id, 'REGISTERED_UNDER'::text,
               'organization'::text, proof.id, NULL::date, NULL::date, NULL::text, proof.observed_on
        FROM read_model.organization_registration AS e
        JOIN ingestion.observation AS proof ON proof.id = e.organization_observation_id
        WHERE e.edge_id > after_id AND (CASE WHEN outgoing THEN e.organization_id ELSE e.legal_unit_id END) = member_id;
    END IF;

    IF requested_type IN ('', 'DECLARES_LOBBYING_CLIENT') THEN
        RETURN QUERY
        SELECT e.edge_id, e.registrant_id, e.legal_unit_id, 'DECLARES_LOBBYING_CLIENT'::text,
               'lobbying_client'::text, proof.id, NULL::date, NULL::date, NULL::text, proof.observed_on
        FROM knowledge.lobbying_client_relation AS e
        JOIN ingestion.observation AS proof ON proof.id = e.client_observation_id
        WHERE e.edge_id > after_id AND (CASE WHEN outgoing THEN e.registrant_id ELSE e.legal_unit_id END) = member_id
          AND read_model.lobbying_client_relation_is_public(e);
    END IF;
    IF requested_type IN ('', 'DECLARED_EMPLOYED_BY') AND EXISTS (
        -- Only expand a chamber register for a name present among candidate jobs.
        -- The current and archive mentions of the same actor can differ.
        SELECT FROM knowledge.identity AS member
        JOIN read_model.projected_identity AS mention ON mention.source_entity_id = member.source_entity_id
        WHERE member.id = member_id AND member.kind = 'person'
          AND CASE WHEN outgoing THEN member.source = 'hatvp'
                   ELSE member.source IN ('assemblee', 'assemblee-archives', 'senat') END
          AND EXISTS (
              SELECT FROM ingestion.position_observation AS job
              JOIN read_model.projected_position AS role ON role.observation_id = job.observation_id
              JOIN read_model.projected_identity AS employer ON employer.entity_id = role.organization_id
              WHERE job.position_kind = 'professional' AND read_model.parliamentary_job(job.title)
                AND role.source = 'hatvp'
                AND CASE WHEN outgoing THEN role.person_id = member.id
                         ELSE read_model.parliamentary_employer_name(employer.display_name, true)
                              = read_model.parliamentary_employer_name(mention.display_name, false) END
          )
    ) THEN
        RETURN QUERY
        SELECT e.edge_id, e.from_id, e.to_id, e.relationship_type, e.fact_kind, e.observation_id,
               e.effective_from, e.effective_to, e.effective_to_precision, e.observed_on
        FROM read_model.declared_employment_graph_edge AS e
        WHERE e.edge_id > after_id AND CASE WHEN outgoing THEN e.from_id = member_id ELSE e.to_id = member_id END;
    END IF;

    IF requested_type IN ('', 'MANAGES') AND to_regclass('knowledge.corporate_mandate_organization') IS NOT NULL THEN
        SELECT array_agg(edge.edge_id) INTO candidates
        FROM knowledge.corporate_mandate_organization AS binding
        JOIN read_model.graph_edge AS edge ON edge.observation_id = binding.position_observation_id
        WHERE (CASE WHEN outgoing THEN edge.from_id ELSE binding.legal_unit_id END) = member_id
          AND edge.fact_kind = 'position' AND edge.relationship_type = 'MANAGES' AND edge.edge_id > after_id;

        IF candidates IS NOT NULL THEN
            RETURN QUERY
            SELECT e.edge_id, e.from_id, e.to_id, e.relationship_type, e.fact_kind, e.observation_id,
                   e.effective_from, e.effective_to, e.effective_to_precision, e.observed_on
            FROM read_model.corporate_mandate_graph_edge AS e WHERE e.edge_id = ANY(candidates);
        END IF;
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.graph_proof_key(requested bigint)
RETURNS TABLE(from_id uuid, to_id uuid, observation_id bigint, unit_id bigint, mandate_batch_id uuid)
LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
DECLARE
    relation text;
BEGIN
    SELECT k.relationship_type INTO relation FROM knowledge.graph_edge_key AS k WHERE k.edge_id = requested;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    IF relation = 'REGISTERED_UNDER' THEN
        RETURN QUERY
        SELECT r.organization_id, r.legal_unit_id, r.organization_observation_id, r.legal_unit_observation_id, NULL::uuid
        FROM read_model.organization_registration AS r WHERE r.edge_id = requested;
        RETURN;
    END IF;

    IF relation = 'DECLARES_LOBBYING_CLIENT' THEN
        RETURN QUERY
        SELECT r.registrant_id, r.legal_unit_id, r.client_observation_id, r.legal_unit_observation_id, NULL::uuid
        FROM read_model.lobbying_client_relation AS r WHERE r.edge_id = requested;
        RETURN;
    END IF;

    IF relation = 'DECLARED_EMPLOYED_BY' THEN
        RETURN QUERY
        SELECT e.from_id, e.to_id, e.observation_id, NULL::bigint, NULL::uuid
        FROM read_model.declared_employment_graph_edge AS e WHERE e.edge_id = requested;
        RETURN;
    END IF;

    IF relation = 'MANAGES' AND to_regclass('knowledge.corporate_mandate_organization') IS NOT NULL THEN
        IF EXISTS (
            SELECT FROM read_model.graph_edge AS e
            JOIN knowledge.corporate_mandate_organization AS binding ON binding.position_observation_id = e.observation_id
            WHERE e.edge_id = requested
        ) THEN
            RETURN QUERY
            SELECT m.from_id, m.to_id, m.claim_observation_id, m.legal_unit_observation_id, m.mandate_batch_id
            FROM read_model.corporate_mandate_graph_proof AS m WHERE m.edge_id = requested;
            IF FOUND THEN
                RETURN;
            END IF;
        END IF;
    END IF;

    RETURN QUERY
    SELECT e.from_id, e.to_id, e.observation_id, NULL::bigint, NULL::uuid
    FROM read_model.graph_edge AS e WHERE e.edge_id = requested AND read_model.ordinary_graph_edge_is_public(e);
END;
$$;
