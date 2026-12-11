SELECT key FROM ingestion.source WHERE key IN ('hatvp', 'bodacc', 'entreprises') ORDER BY key FOR NO KEY UPDATE;
-- Follow the order of the projection's writes to the foreign key parent tables.
LOCK TABLE knowledge.identity, knowledge.position, ingestion.organization_observation,
    ingestion.bodacc_mandate_check IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE knowledge.corporate_mandate_organization (
    position_observation_id bigint PRIMARY KEY REFERENCES knowledge.position (observation_id),
    position_key text NOT NULL UNIQUE,
    mandate_batch_id uuid NOT NULL REFERENCES ingestion.bodacc_mandate_check (batch_id),
    siren text NOT NULL CHECK (ingestion.is_valid_siren(siren)),
    legal_unit_id uuid NOT NULL REFERENCES knowledge.identity (id),
    legal_unit_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id)
);

CREATE INDEX corporate_mandate_organization_unit_idx
    ON knowledge.corporate_mandate_organization (legal_unit_id, position_observation_id);
CREATE INDEX corporate_mandate_organization_siren_idx ON knowledge.corporate_mandate_organization (siren);

CREATE FUNCTION knowledge.refresh_corporate_mandate_organizations(requested_position text, requested_siren text)
RETURNS void LANGUAGE sql VOLATILE AS $$
    WITH mandates AS MATERIALIZED (
        SELECT mandate.position_observation_id, mandate.position_key, mandate.batch_id, mandate.siren
        FROM read_model.bodacc_mandate AS mandate
        WHERE (requested_position IS NULL OR mandate.position_key = requested_position)
          AND (requested_siren IS NULL OR mandate.siren = requested_siren)
    ), candidates AS MATERIALIZED (
        SELECT mandate.position_observation_id, mandate.position_key, mandate.batch_id AS mandate_batch_id,
               mandate.siren, unit.entity_id AS legal_unit_id, unit.observation_id AS legal_unit_observation_id
        FROM mandates AS mandate
        CROSS JOIN LATERAL (
            SELECT visible.entity_id, visible.observation_id
            FROM read_model.verified_legal_unit_registration AS visible
            WHERE visible.siren = mandate.siren
            LIMIT 1
        ) AS unit
    ), removed AS (
        DELETE FROM knowledge.corporate_mandate_organization AS previous
        WHERE (requested_position IS NULL OR previous.position_key = requested_position)
          AND (requested_siren IS NULL OR previous.siren = requested_siren)
          AND NOT EXISTS (SELECT FROM candidates WHERE candidates.position_key = previous.position_key)
    )
    INSERT INTO knowledge.corporate_mandate_organization AS stored
        (position_observation_id, position_key, mandate_batch_id, siren, legal_unit_id, legal_unit_observation_id)
    SELECT position_observation_id, position_key, mandate_batch_id, siren, legal_unit_id, legal_unit_observation_id
    FROM candidates
    ON CONFLICT (position_key) DO UPDATE SET
        position_observation_id = EXCLUDED.position_observation_id,
        mandate_batch_id = EXCLUDED.mandate_batch_id,
        siren = EXCLUDED.siren,
        legal_unit_id = EXCLUDED.legal_unit_id,
        legal_unit_observation_id = EXCLUDED.legal_unit_observation_id
    WHERE (stored.position_observation_id, stored.mandate_batch_id, stored.siren, stored.legal_unit_id, stored.legal_unit_observation_id)
       IS DISTINCT FROM
          (EXCLUDED.position_observation_id, EXCLUDED.mandate_batch_id, EXCLUDED.siren,
           EXCLUDED.legal_unit_id, EXCLUDED.legal_unit_observation_id);
$$;

-- A lookup checks the exact published check and registry edition stored with the fact.
CREATE FUNCTION read_model.corporate_mandate_organization_is_public(binding knowledge.corporate_mandate_organization)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM read_model.bodacc_mandate AS mandate
        WHERE (mandate.batch_id, mandate.position_observation_id, mandate.position_key, mandate.siren)
           = (binding.mandate_batch_id, binding.position_observation_id, binding.position_key, binding.siren)
    ) AND EXISTS (
        SELECT FROM read_model.verified_legal_unit_registration AS unit
        WHERE (unit.siren, unit.entity_id, unit.observation_id)
           = (binding.siren, binding.legal_unit_id, binding.legal_unit_observation_id)
    );
END;
$$;

CREATE VIEW read_model.corporate_mandate_organization AS
SELECT binding.* FROM knowledge.corporate_mandate_organization AS binding
WHERE read_model.corporate_mandate_organization_is_public(binding);

CREATE VIEW read_model.corporate_mandate_graph_edge AS
SELECT edge.edge_id, edge.from_id, binding.legal_unit_id AS to_id, edge.relationship_type, edge.fact_kind,
       edge.observation_id, edge.source, edge.revision, edge.title, edge.effective_from, edge.effective_to,
       edge.effective_from_precision, edge.effective_to_precision, edge.observed_on, edge.assertion_kind, edge.locator, edge.document_id
FROM read_model.graph_edge AS edge
JOIN read_model.corporate_mandate_organization AS binding ON binding.position_observation_id = edge.observation_id
WHERE edge.source = 'hatvp' AND edge.fact_kind = 'position' AND edge.relationship_type = 'MANAGES'
  AND read_model.ordinary_graph_edge_is_public(edge);

CREATE VIEW read_model.corporate_mandate_graph_proof AS
SELECT edge.edge_id, edge.from_id, edge.to_id, edge.observation_id AS claim_observation_id,
       binding.legal_unit_observation_id, binding.mandate_batch_id
FROM read_model.corporate_mandate_graph_edge AS edge
JOIN knowledge.corporate_mandate_organization AS binding ON binding.position_observation_id = edge.observation_id;

CREATE OR REPLACE VIEW read_model.organization_legal_graph_proof AS
SELECT edge_id, organization_id AS from_id, legal_unit_id AS to_id,
       organization_observation_id AS claim_observation_id, legal_unit_observation_id
FROM read_model.organization_registration
UNION ALL
SELECT edge_id, registrant_id, legal_unit_id, client_observation_id, legal_unit_observation_id
FROM read_model.lobbying_client_relation
UNION ALL
SELECT edge_id, from_id, to_id, claim_observation_id, legal_unit_observation_id
FROM read_model.corporate_mandate_graph_proof;

SELECT knowledge.refresh_corporate_mandate_organizations(NULL, NULL);
