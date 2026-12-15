-- Keep the dates of the register apart from employment and client status.
ALTER TABLE ingestion.lobbying_client_observation
    ADD COLUMN added_at timestamp,
    ADD COLUMN deactivated_at timestamp,
    ADD COLUMN ceased_on date;

CREATE OR REPLACE VIEW read_model.lobbying_client AS
SELECT registrant.organization_id, registrant.source, registrant.revision, registrant.document_id,
       detail.observation_id, detail.batch_id, detail.organization_key, detail.identifier_type, detail.identifier,
       detail.client_name, detail.is_former, proof.external_id, proof.locator, proof.assertion_kind, proof.observed_on,
       detail.search_vector, detail.added_at, detail.deactivated_at, detail.ceased_on
FROM ingestion.lobbying_client_observation AS detail
JOIN read_model.lobbying_registrant AS registrant
    ON (registrant.batch_id, registrant.organization_key) = (detail.batch_id, detail.organization_key)
CROSS JOIN LATERAL (
    SELECT external_id, locator, assertion_kind, observed_on
    FROM ingestion.public_observation
    WHERE id = detail.observation_id AND batch_id = detail.batch_id
    LIMIT 1
) AS proof
WHERE NOT EXISTS (
    SELECT FROM ingestion.observation_document AS linked
    JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
    WHERE linked.observation_id IN (detail.observation_id, (
        SELECT declaration.observation_id FROM ingestion.organization_observation AS declaration
        WHERE (declaration.batch_id, declaration.source_entity_id) = (detail.batch_id, detail.organization_key)))
);

DO $schema$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE OR REPLACE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
            SELECT CASE kind
                WHEN 'ballot' THEN EXISTS (SELECT FROM read_model.parliament_ballot WHERE observation_id = proof_id)
                WHEN 'declaration' THEN EXISTS (SELECT FROM read_model.declaration WHERE observation_id = proof_id)
                WHEN 'interest' THEN EXISTS (SELECT FROM read_model.interest WHERE observation_id = proof_id)
                WHEN 'lobbying_exercise' THEN EXISTS (SELECT FROM read_model.lobbying_exercise WHERE observation_id = proof_id)
                WHEN 'lobbying_activity' THEN EXISTS (SELECT FROM read_model.lobbying_activity WHERE observation_id = proof_id)
                WHEN 'lobbying_client' THEN EXISTS (SELECT FROM read_model.lobbying_client WHERE observation_id = proof_id)
                ELSE false END
        $proof$;
    END IF;
END
$schema$;

-- The older schema already has these keys. Preserve edge ids, pending work
-- and all verification evidence when upgrading a populated directory.
DO $schema$
BEGIN
    IF to_regclass('knowledge.lobbying_client_relation') IS NULL THEN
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
    END IF;
END
$schema$;

-- Reuse an existing job, lease or failed attempt. A restored installation
-- can have projected a newer edition before this relation was maintained.
INSERT INTO knowledge.registry_followup(kind, event_id)
SELECT 'directory', event_id FROM knowledge.current_registry_event
ON CONFLICT (kind) DO NOTHING;

CREATE OR REPLACE VIEW ingestion.active_lobbying_client_siren AS
SELECT client.observation_id, client.batch_id, client.organization_key, client.identifier, client.is_former,
       client.client_name, proof.external_id, proof.locator, batch.document_id, batch.revision,
       declaration.observation_id AS registrant_observation_id
FROM ingestion.lobbying_client_observation AS client
JOIN ingestion.batch AS batch ON batch.id = client.batch_id AND batch.source = 'lobbying'
    AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
JOIN knowledge.source_projection AS active ON (active.source, active.revision) = (batch.source, batch.revision)
    AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
                    AND newer.publication_scope = '' AND newer.revision > batch.revision)
JOIN ingestion.document AS document ON (document.source, document.id) = (batch.source, batch.document_id)
JOIN ingestion.organization_observation AS declaration
    ON (declaration.batch_id, declaration.source_entity_id) = (client.batch_id, client.organization_key)
    AND declaration.organization_kind = 'registered_interest_organization'
JOIN LATERAL (
    SELECT * FROM ingestion.public_observation WHERE id = declaration.observation_id AND batch_id = batch.id LIMIT 1
) AS registrant_proof
    ON registrant_proof.assertion_kind = 'declaration'
JOIN LATERAL (
    SELECT * FROM ingestion.public_observation WHERE id = client.observation_id AND batch_id = batch.id LIMIT 1
) AS proof ON proof.assertion_kind = 'declaration'
WHERE client.identifier_type = 'SIREN' AND ingestion.is_valid_siren(client.identifier)
  AND document.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
  AND registrant_proof.external_id = client.organization_key AND registrant_proof.source_record_id = client.organization_key
  AND registrant_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
  AND split_part(proof.locator, '.clients[', 1) = ANY(
      coalesce(declaration.lobbying_locators, ARRAY[registrant_proof.locator]))
  AND proof.locator ~ '^\$\.publications\[[0-9]+\]\.clients\[[0-9]+\]$'
  AND proof.external_id = client.organization_key || ':client:SIREN:' || client.identifier
  AND proof.source_record_id = proof.external_id
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id IN (client.observation_id, declaration.observation_id)
  );

CREATE OR REPLACE VIEW read_model.lobbying_client_siren AS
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

CREATE OR REPLACE VIEW knowledge.directory_sponsor AS
SELECT source, batch_id, document_id, observation_id, siren, registry_identifiers, 20 AS priority
FROM knowledge.organization_siren WHERE purpose IN ('registration', 'identity')
UNION ALL
SELECT 'lobbying', batch_id, document_id, observation_id, identifier, ARRAY['siren:' || identifier], 15
FROM read_model.lobbying_client_siren;

CREATE OR REPLACE FUNCTION knowledge.refresh_lobbying_client_relations(requested_siren text) RETURNS void
LANGUAGE sql VOLATILE SET jit = off SET plan_cache_mode = force_custom_plan AS $$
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
CREATE OR REPLACE FUNCTION read_model.lobbying_client_relation_is_public(relation knowledge.lobbying_client_relation)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM read_model.lobbying_client_siren AS client
        WHERE (client.observation_id, client.organization_id, client.identifier)
           = (relation.client_observation_id, relation.registrant_id, relation.siren)
    ) AND EXISTS (
        SELECT FROM knowledge.verified_unit AS unit
        WHERE (unit.siren, unit.entity_id, unit.observation_id)
           = (relation.siren, relation.legal_unit_id, relation.legal_unit_observation_id)
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.lobbying_client_relation AS
SELECT relation.* FROM knowledge.lobbying_client_relation AS relation
WHERE read_model.lobbying_client_relation_is_public(relation);

-- A declared client has its own two proofs even on a database without
-- the older parliamentary employment and corporate mandate projections.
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
    IF to_regclass('read_model.declared_employment_graph_edge') IS NULL THEN
        RETURN;
    END IF;
    IF requested_type IN ('', 'DECLARED_EMPLOYED_BY') THEN
        -- A withdrawn alias can expose the original employer again.
        SELECT array_agg(role.observation_id) INTO candidates
        FROM read_model.projected_declared_parliamentary_employment AS role
        WHERE CASE WHEN outgoing THEN role.person_id = member_id
                   ELSE role.employer_person_id = member_id OR EXISTS (
                       SELECT FROM knowledge.identity_evidence AS actor
                       WHERE actor.observation_id = role.employer_observation_id AND actor.entity_id = member_id)
              END;

        IF candidates IS NOT NULL THEN
            RETURN QUERY
            SELECT e.edge_id, e.from_id, e.to_id, e.relationship_type, e.fact_kind, e.observation_id,
                   e.effective_from, e.effective_to, e.effective_to_precision, e.observed_on
            FROM read_model.declared_employment_graph_edge AS e
            JOIN ingestion.source AS current ON (current.key, current.revision) = (e.source, e.revision)
            WHERE e.observation_id = ANY(candidates) AND e.edge_id > after_id
              AND (CASE WHEN outgoing THEN e.from_id ELSE e.to_id END) = member_id;
        END IF;
    END IF;
    IF requested_type IN ('', 'MANAGES') THEN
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

-- These ids have already passed all visibility checks in this read-only
-- snapshot. In particular, do not resolve company identities a second time.
CREATE OR REPLACE FUNCTION read_model.graph_descriptions(ids bigint[])
RETURNS TABLE(edge_id bigint, fact_kind text, observation_id bigint, title text, observed_on date,
              effective_from date, effective_to date, effective_from_precision text, effective_to_precision text)
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    found_count integer;
BEGIN
    RETURN QUERY
    SELECT e.edge_id, e.fact_kind, e.observation_id, e.title, e.observed_on, e.effective_from,
           e.effective_to, e.effective_from_precision, e.effective_to_precision
    FROM read_model.graph_edge AS e WHERE e.edge_id = ANY(ids);
    GET DIAGNOSTICS found_count = ROW_COUNT;
    IF found_count = cardinality(ids) THEN
        RETURN;
    END IF;

    RETURN QUERY
    SELECT e.edge_id, 'organization'::text, o.id, NULL::text, o.observed_on,
           NULL::date, NULL::date, NULL::text, NULL::text
    FROM knowledge.organization_registration AS e
    JOIN ingestion.observation AS o ON o.id = e.organization_observation_id
    WHERE e.edge_id = ANY(ids);

    RETURN QUERY
    SELECT e.edge_id, 'lobbying_client'::text, o.id,
           CASE client.is_former WHEN true THEN 'Ancien client déclaré'
                WHEN false THEN NULL ELSE 'Statut du client non précisé' END,
           o.observed_on, NULL::date, NULL::date, NULL::text, NULL::text
    FROM knowledge.lobbying_client_relation AS e
    JOIN ingestion.lobbying_client_observation AS client ON client.observation_id = e.client_observation_id
    JOIN ingestion.observation AS o ON o.id = e.client_observation_id
    WHERE e.edge_id = ANY(ids);
    IF to_regclass('read_model.declared_employment_graph_edge') IS NULL THEN
        RETURN;
    END IF;
    IF EXISTS (SELECT FROM knowledge.graph_edge_key AS k
               WHERE k.edge_id = ANY(ids) AND k.relationship_type = 'DECLARED_EMPLOYED_BY') THEN
        RETURN QUERY
        SELECT e.edge_id, e.fact_kind, e.observation_id, e.title, e.observed_on, e.effective_from,
               e.effective_to, e.effective_from_precision, e.effective_to_precision
        FROM read_model.declared_employment_graph_edge AS e WHERE e.edge_id = ANY(ids);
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

    IF to_regclass('read_model.declared_employment_graph_edge') IS NOT NULL THEN
        IF relation = 'DECLARED_EMPLOYED_BY' THEN
            RETURN QUERY
            SELECT e.from_id, e.to_id, e.observation_id, NULL::bigint, NULL::uuid
            FROM read_model.declared_employment_graph_edge AS e
            JOIN ingestion.source AS current ON (current.key, current.revision) = (e.source, e.revision)
            WHERE e.edge_id = requested;
            RETURN;
        ELSIF relation = 'MANAGES' AND EXISTS (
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
