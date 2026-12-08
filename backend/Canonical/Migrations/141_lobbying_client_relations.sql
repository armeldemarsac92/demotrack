SELECT key FROM ingestion.source WHERE key IN ('lobbying', 'entreprises') ORDER BY key FOR NO KEY UPDATE;
-- Follow projection and ingestion order for the foreign key parent tables.
LOCK TABLE knowledge.identity, knowledge.graph_edge_key, ingestion.organization_observation,
    ingestion.lobbying_client_observation IN SHARE ROW EXCLUSIVE MODE;

CREATE FUNCTION ingestion.is_valid_siren(candidate text) RETURNS boolean
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT CASE WHEN candidate ~ '^[0-9]{9}$' AND candidate <> '000000000' THEN (
        SELECT sum(CASE WHEN position % 2 = 1 THEN digit
                        ELSE 2 * digit - CASE WHEN digit >= 5 THEN 9 ELSE 0 END END) % 10 = 0
        FROM generate_series(1, 9) AS slot(position)
        CROSS JOIN LATERAL (VALUES (substr(candidate, slot.position, 1)::integer)) AS value(digit)
    ) ELSE false END;
$$;

CREATE INDEX lobbying_client_siren_idx ON ingestion.lobbying_client_observation (identifier, batch_id, observation_id)
    WHERE identifier_type = 'SIREN';

CREATE VIEW ingestion.active_lobbying_client_siren AS
SELECT client.observation_id, client.batch_id, client.organization_key, client.identifier, client.is_former,
       client.client_name, proof.external_id, proof.locator, batch.document_id, batch.revision,
       declaration.observation_id AS registrant_observation_id
FROM ingestion.lobbying_client_observation AS client
JOIN ingestion.batch AS batch ON batch.id = client.batch_id AND batch.source = 'lobbying'
    AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
JOIN ingestion.document AS document ON (document.source, document.id) = (batch.source, batch.document_id)
JOIN ingestion.organization_observation AS declaration
    ON (declaration.batch_id, declaration.source_entity_id) = (client.batch_id, client.organization_key)
    AND declaration.organization_kind = 'registered_interest_organization'
JOIN ingestion.public_observation_by_id(declaration.observation_id) AS registrant_proof
    ON registrant_proof.assertion_kind = 'declaration'
JOIN ingestion.public_observation_by_id(client.observation_id) AS proof ON proof.assertion_kind = 'declaration'
WHERE client.identifier_type = 'SIREN' AND ingestion.is_valid_siren(client.identifier)
  AND document.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
  AND registrant_proof.external_id = client.organization_key AND registrant_proof.source_record_id = client.organization_key
  AND registrant_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
  AND starts_with(proof.locator, registrant_proof.locator)
  AND substr(proof.locator, length(registrant_proof.locator) + 1) ~ '^\.clients\[[0-9]+\]$'
  AND proof.external_id = client.organization_key || ':client:SIREN:' || client.identifier
  AND proof.source_record_id = proof.external_id
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id IN (client.observation_id, declaration.observation_id)
  );

CREATE VIEW read_model.lobbying_client_siren AS
SELECT registrant.organization_id, client.*
FROM ingestion.active_lobbying_client_siren AS client
JOIN knowledge.source_projection AS published ON (published.source, published.revision) = ('lobbying', client.revision)
JOIN LATERAL (
    SELECT identity.entity_id AS organization_id
    FROM read_model.projected_identity AS identity
    WHERE identity.observation_id = client.registrant_observation_id AND identity.kind = 'organization'
      AND (identity.source, identity.revision, identity.source_entity_id) = ('lobbying', client.revision, client.organization_key)
    LIMIT 1
) AS registrant ON true;

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_directory_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.organization_observation AS organization
        JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
            AND batch.source IN ('dila', 'lobbying')
        JOIN ingestion.source AS active ON active.key = batch.source AND active.revision = batch.revision
        CROSS JOIN LATERAL (
            SELECT 1 FROM ingestion.public_observation
            WHERE id = organization.observation_id AND assertion_kind IN ('official_record', 'declaration')
            LIMIT 1
        ) AS proof
        WHERE organization.registry_identifiers @> ARRAY['siren:' || requested_siren]
    ) OR EXISTS (
        SELECT FROM read_model.lobbying_client_siren AS client WHERE client.identifier = requested_siren
    );
$$;

-- A lookup can run before the accepted client edition reaches the projection.
CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.legal_unit_has_public_attestation(requested_siren)
        OR EXISTS (SELECT FROM ingestion.active_lobbying_client_siren AS client WHERE client.identifier = requested_siren)
        OR EXISTS (SELECT FROM ingestion.verified_hatvp_municipal_mandate AS mandate WHERE mandate.siren = requested_siren)
        OR EXISTS (
            SELECT FROM read_model.legal_unit_status AS legal
            WHERE legal.siren = requested_siren AND legal.outcome IN ('restricted', 'outside-scope')
              AND (EXISTS (
                  SELECT FROM ingestion.verified_bodacc_mandate AS mandate WHERE mandate.siren = requested_siren
              ) OR EXISTS (
                  SELECT FROM ingestion.active_public_contract_party AS party
                  CROSS JOIN LATERAL (
                      SELECT buyer_siret, buyer_identifier_valid
                      FROM ingestion.active_public_contract_evidence
                      WHERE observation_id = party.observation_id
                      LIMIT 1
                  ) AS market
                  WHERE party.siren = requested_siren AND party.identifier_valid AND (
                      NOT market.buyer_identifier_valid OR left(market.buyer_siret, 9) = requested_siren
                      OR NOT EXISTS (
                          SELECT FROM read_model.legal_unit_status AS buyer
                          WHERE buyer.siren = left(market.buyer_siret, 9) AND buyer.outcome IN ('restricted', 'outside-scope')
                      )
                  )
              ))
        );
$$;

CREATE TABLE knowledge.lobbying_client_relation (
    edge_id bigint PRIMARY KEY REFERENCES knowledge.graph_edge_key (edge_id),
    registrant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    legal_unit_id uuid NOT NULL REFERENCES knowledge.identity (id),
    siren text NOT NULL CHECK (ingestion.is_valid_siren(siren)),
    client_observation_id bigint NOT NULL UNIQUE REFERENCES ingestion.lobbying_client_observation (observation_id),
    legal_unit_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    UNIQUE (registrant_id, siren),
    CHECK (registrant_id <> legal_unit_id)
);

CREATE INDEX lobbying_client_relation_registrant_idx ON knowledge.lobbying_client_relation (registrant_id, edge_id);
CREATE INDEX lobbying_client_relation_unit_idx ON knowledge.lobbying_client_relation (legal_unit_id, edge_id);
CREATE INDEX lobbying_client_relation_siren_idx ON knowledge.lobbying_client_relation (siren);

CREATE FUNCTION knowledge.refresh_lobbying_client_relations(requested_siren text) RETURNS void
LANGUAGE sql VOLATILE AS $$
    WITH units AS MATERIALIZED (
        SELECT unit.entity_id, unit.siren, unit.observation_id
        FROM read_model.verified_legal_unit_registration AS unit
        WHERE requested_siren IS NULL OR unit.siren = requested_siren
    ), candidates AS MATERIALIZED (
        SELECT client.organization_id AS registrant_id, client.external_id AS claim_key,
               unit.entity_id AS legal_unit_id, unit.siren,
               client.observation_id AS client_observation_id, unit.observation_id AS legal_unit_observation_id,
               stable.edge_id
        FROM units AS unit
        CROSS JOIN LATERAL (
            SELECT visible.organization_id, visible.observation_id, visible.external_id
            FROM read_model.lobbying_client_siren AS visible
            WHERE visible.identifier = unit.siren AND visible.organization_key <> 'lobbying:org:SIREN:' || unit.siren
            OFFSET 0
        ) AS client
        LEFT JOIN knowledge.graph_edge_key AS stable
            ON (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type, stable.publication_scope)
               = ('lobbying', 'lobbying_client', client.external_id, 'DECLARES_LOBBYING_CLIENT', '')
    ), allocated AS (
        INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type)
        SELECT 'lobbying', 'lobbying_client', candidate.claim_key, 'DECLARES_LOBBYING_CLIENT'
        FROM candidates AS candidate
        WHERE candidate.edge_id IS NULL
        RETURNING edge_id, external_id
    ), removed AS (
        DELETE FROM knowledge.lobbying_client_relation AS previous
        WHERE (requested_siren IS NULL OR previous.siren = requested_siren)
          AND NOT EXISTS (
              SELECT FROM candidates WHERE (candidates.registrant_id, candidates.siren) = (previous.registrant_id, previous.siren)
          )
    )
    INSERT INTO knowledge.lobbying_client_relation AS stored
        (edge_id, registrant_id, legal_unit_id, siren, client_observation_id, legal_unit_observation_id)
    SELECT coalesce(candidate.edge_id, allocated.edge_id), candidate.registrant_id, candidate.legal_unit_id,
           candidate.siren, candidate.client_observation_id, candidate.legal_unit_observation_id
    FROM candidates AS candidate
    LEFT JOIN allocated ON allocated.external_id = candidate.claim_key
    ON CONFLICT (registrant_id, siren) DO UPDATE SET
        edge_id = EXCLUDED.edge_id,
        legal_unit_id = EXCLUDED.legal_unit_id,
        client_observation_id = EXCLUDED.client_observation_id,
        legal_unit_observation_id = EXCLUDED.legal_unit_observation_id
    WHERE (stored.edge_id, stored.legal_unit_id, stored.client_observation_id, stored.legal_unit_observation_id)
       IS DISTINCT FROM
          (EXCLUDED.edge_id, EXCLUDED.legal_unit_id, EXCLUDED.client_observation_id, EXCLUDED.legal_unit_observation_id);
$$;

-- Check the two exact observations of an already selected relation.
CREATE FUNCTION read_model.lobbying_client_relation_is_public(relation knowledge.lobbying_client_relation)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM read_model.lobbying_client_siren AS client
        WHERE (client.observation_id, client.organization_id, client.identifier)
           = (relation.client_observation_id, relation.registrant_id, relation.siren)
    ) AND EXISTS (
        SELECT FROM read_model.verified_legal_unit_registration AS unit
        WHERE (unit.siren, unit.entity_id, unit.observation_id)
           = (relation.siren, relation.legal_unit_id, relation.legal_unit_observation_id)
    );
END;
$$;

CREATE VIEW read_model.lobbying_client_relation AS
SELECT relation.* FROM knowledge.lobbying_client_relation AS relation
WHERE read_model.lobbying_client_relation_is_public(relation);

CREATE VIEW knowledge.organization_legal_graph_proof AS
SELECT edge_id, organization_observation_id AS claim_observation_id, legal_unit_observation_id
FROM knowledge.organization_registration
UNION ALL
SELECT edge_id, client_observation_id, legal_unit_observation_id FROM knowledge.lobbying_client_relation;

CREATE VIEW read_model.organization_legal_graph_proof AS
SELECT edge_id, organization_id AS from_id, legal_unit_id AS to_id,
       organization_observation_id AS claim_observation_id, legal_unit_observation_id
FROM read_model.organization_registration
UNION ALL
SELECT edge_id, registrant_id, legal_unit_id, client_observation_id, legal_unit_observation_id
FROM read_model.lobbying_client_relation;

CREATE VIEW read_model.organization_legal_graph_edge AS
SELECT * FROM read_model.organization_registration_graph_edge
UNION ALL
SELECT relation.edge_id, relation.registrant_id, relation.legal_unit_id,
       'DECLARES_LOBBYING_CLIENT', 'lobbying_client', proof.id, batch.source, batch.revision,
       CASE client.is_former WHEN true THEN 'Ancien client déclaré'
                             WHEN false THEN NULL ELSE 'Statut du client non précisé' END,
       NULL, NULL, NULL, NULL, proof.observed_on, proof.assertion_kind, proof.locator, batch.document_id
FROM read_model.lobbying_client_relation AS relation
JOIN ingestion.lobbying_client_observation AS client ON client.observation_id = relation.client_observation_id
JOIN ingestion.observation AS proof ON proof.id = relation.client_observation_id
JOIN ingestion.batch AS batch ON batch.id = proof.batch_id;

SELECT knowledge.refresh_lobbying_client_relations(NULL);

-- Existing published declarations can also attest a new lookup. Preserve the
-- priorities, leases and follow-up dates of any requests already scheduled.
INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
SELECT 'entreprises', client.identifier, max(client.document_id), 15
FROM read_model.lobbying_client_siren AS client
GROUP BY client.identifier
ORDER BY client.identifier
ON CONFLICT (kind, request_key) DO NOTHING;
