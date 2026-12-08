-- Fence both source writers before taking the parent-table locks needed by the
-- foreign keys. Projections write identities before graph keys.
SELECT key FROM ingestion.source WHERE key IN ('dila', 'entreprises') ORDER BY key FOR NO KEY UPDATE;
LOCK TABLE knowledge.identity, knowledge.graph_edge_key, ingestion.organization_observation IN SHARE ROW EXCLUSIVE MODE;

CREATE TABLE knowledge.organization_registration (
    edge_id bigint PRIMARY KEY REFERENCES knowledge.graph_edge_key (edge_id),
    organization_id uuid NOT NULL UNIQUE REFERENCES knowledge.identity (id),
    legal_unit_id uuid NOT NULL REFERENCES knowledge.identity (id),
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$'),
    organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    legal_unit_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    CHECK (organization_id <> legal_unit_id)
);

CREATE INDEX organization_registration_legal_unit_idx ON knowledge.organization_registration (legal_unit_id, edge_id);
CREATE INDEX organization_registration_siren_idx ON knowledge.organization_registration (siren);

CREATE VIEW read_model.verified_legal_unit_registration AS
SELECT unit.*
FROM read_model.legal_unit AS unit
JOIN ingestion.organization_observation AS detail ON detail.observation_id = unit.observation_id
JOIN ingestion.observation AS proof ON proof.id = unit.observation_id
WHERE detail.organization_kind = 'legal_unit' AND detail.invalid_siret IS NOT TRUE
  AND detail.registry_identifiers = ARRAY['siren:' || unit.siren]
  AND proof.assertion_kind = 'official_record' AND proof.locator = '$.results[0]'
  AND proof.external_id = 'entreprises:siren:' || unit.siren AND proof.source_record_id = proof.external_id
  AND unit.document_url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || unit.siren;

CREATE FUNCTION read_model.public_directory_registration_observation(requested_observation bigint)
RETURNS SETOF ingestion.public_observation LANGUAGE sql STABLE STRICT ROWS 1 AS $$
    SELECT proof.*
    FROM ingestion.public_observation_by_id(requested_observation) AS proof
    WHERE (proof.kind, proof.assertion_kind) = ('organization', 'official_record')
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_document AS linked
          JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
          WHERE linked.observation_id = requested_observation
      );
$$;

CREATE FUNCTION knowledge.refresh_organization_registrations(requested_siren text) RETURNS void
LANGUAGE sql VOLATILE AS $$
    WITH candidates AS MATERIALIZED (
        SELECT service.entity_id AS organization_id, service.source_entity_id AS service_key,
               unit.entity_id AS legal_unit_id, unit.siren,
               service.observation_id AS organization_observation_id, unit.observation_id AS legal_unit_observation_id,
               stable.edge_id
        FROM read_model.verified_legal_unit_registration AS unit
        JOIN ingestion.organization_observation AS detail ON detail.registry_identifiers @> ARRAY['siren:' || unit.siren]
        JOIN read_model.projected_identity AS service ON service.observation_id = detail.observation_id
            AND service.source = 'dila' AND service.kind = 'organization'
        JOIN read_model.public_directory_registration_observation(service.observation_id) AS proof ON true
        LEFT JOIN knowledge.graph_edge_key AS stable
            ON (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type, stable.publication_scope)
               = ('dila', 'organization_registration', service.source_entity_id, 'REGISTERED_UNDER', unit.siren)
        WHERE (requested_siren IS NULL OR unit.siren = requested_siren)
          AND detail.organization_kind = 'administrative_service' AND detail.invalid_siret IS NOT TRUE
          AND read_model.source_edition_is_current(service.source, service.revision)
          AND NOT EXISTS (
              SELECT FROM unnest(detail.registry_identifiers) AS key(value)
              WHERE (starts_with(key.value, 'siren:') AND key.value <> 'siren:' || unit.siren)
                 OR (starts_with(key.value, 'siret:') AND substr(key.value, 7, 9) <> unit.siren)
          )
    ), allocated AS (
        INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type, publication_scope)
        SELECT 'dila', 'organization_registration', candidate.service_key, 'REGISTERED_UNDER', candidate.siren
        FROM candidates AS candidate
        WHERE candidate.edge_id IS NULL
        RETURNING edge_id, external_id, publication_scope
    ), removed AS (
        DELETE FROM knowledge.organization_registration AS previous
        WHERE (requested_siren IS NULL OR previous.siren = requested_siren)
          AND NOT EXISTS (SELECT FROM candidates WHERE candidates.organization_id = previous.organization_id)
    )
    INSERT INTO knowledge.organization_registration AS stored
        (edge_id, organization_id, legal_unit_id, siren, organization_observation_id, legal_unit_observation_id)
    SELECT coalesce(candidate.edge_id, allocated.edge_id), candidate.organization_id, candidate.legal_unit_id,
           candidate.siren, candidate.organization_observation_id, candidate.legal_unit_observation_id
    FROM candidates AS candidate
    LEFT JOIN allocated ON (allocated.external_id, allocated.publication_scope) = (candidate.service_key, candidate.siren)
    ON CONFLICT (organization_id) DO UPDATE SET
        edge_id = EXCLUDED.edge_id,
        legal_unit_id = EXCLUDED.legal_unit_id,
        siren = EXCLUDED.siren,
        organization_observation_id = EXCLUDED.organization_observation_id,
        legal_unit_observation_id = EXCLUDED.legal_unit_observation_id
    WHERE (stored.edge_id, stored.legal_unit_id, stored.organization_observation_id, stored.legal_unit_observation_id)
       IS DISTINCT FROM
          (EXCLUDED.edge_id, EXCLUDED.legal_unit_id, EXCLUDED.organization_observation_id, EXCLUDED.legal_unit_observation_id);
$$;

-- Read checks bind both exact records to published editions and protect against
-- withdrawals as soon as they are recorded, including an attached document.
CREATE VIEW read_model.organization_registration AS
SELECT registration.*
FROM knowledge.organization_registration AS registration
JOIN read_model.projected_identity AS service
    ON (service.entity_id, service.observation_id) = (registration.organization_id, registration.organization_observation_id)
    AND service.source = 'dila'
JOIN read_model.public_directory_registration_observation(registration.organization_observation_id) AS proof ON true
JOIN read_model.verified_legal_unit_registration AS unit ON (unit.siren, unit.entity_id, unit.observation_id)
    = (registration.siren, registration.legal_unit_id, registration.legal_unit_observation_id)
WHERE read_model.source_edition_is_current(service.source, service.revision);

CREATE VIEW read_model.organization_registration_graph_edge AS
SELECT registration.edge_id, registration.organization_id AS from_id, registration.legal_unit_id AS to_id,
       'REGISTERED_UNDER'::text AS relationship_type, 'organization'::text AS fact_kind,
       proof.id AS observation_id, batch.source, batch.revision, NULL::text AS title,
       NULL::date AS effective_from, NULL::date AS effective_to,
       NULL::text AS effective_from_precision, NULL::text AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, batch.document_id
FROM read_model.organization_registration AS registration
JOIN ingestion.observation AS proof ON proof.id = registration.organization_observation_id
JOIN ingestion.batch AS batch ON batch.id = proof.batch_id;

-- The source locks fence this one-time reconciliation until migration commits.
SELECT knowledge.refresh_organization_registrations(NULL);
