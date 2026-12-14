-- Small databases have not imported the historical registers. Keep their column
-- names and identifiers, so that exactly the same query reads both histories.
DO $$
BEGIN
    IF to_regclass('ingestion.legal_unit_observation') IS NOT NULL THEN
        RETURN;
    END IF;
    CREATE TABLE ingestion.legal_unit_observation (
        batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
        siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
        outcome text NOT NULL CHECK (outcome IN ('checked', 'restricted', 'outside-scope')),
        legal_form text CHECK (legal_form ~ '^[3-9][0-9]{3}$'),
        activity_code text CHECK (activity_code ~ '^[0-9]{2}\.[0-9]{2}[A-Z]$'),
        administrative_state text CHECK (administrative_state IN ('A', 'C')),
        created_on date,
        closed_on date,
        headquarters_siret text CHECK (headquarters_siret ~ '^[0-9]{14}$' AND left(headquarters_siret, 9) = siren),
        CHECK (CASE WHEN outcome = 'checked' THEN legal_form IS NOT NULL AND administrative_state IS NOT NULL
                    ELSE legal_form IS NULL AND activity_code IS NULL AND administrative_state IS NULL
                        AND created_on IS NULL AND closed_on IS NULL AND headquarters_siret IS NULL END)
    );

    CREATE INDEX organization_registry_identifiers_idx
        ON ingestion.organization_observation USING gin (registry_identifiers);

    ALTER TABLE ingestion.organization_observation ADD COLUMN usage_name text;
    CREATE TABLE ingestion.observation_document (
        observation_id bigint PRIMARY KEY REFERENCES ingestion.observation (id),
        document_id bigint NOT NULL REFERENCES ingestion.document (id)
    );
    CREATE VIEW ingestion.withdrawn_document AS
    SELECT document.id FROM ingestion.document AS document JOIN ingestion.withdrawal AS withdrawal
      ON (withdrawal.source, withdrawal.scope, withdrawal.external_id) = (document.source, 'document', document.external_id);

    CREATE TABLE knowledge.identity_candidate (
        claim_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
        decision_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
        claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
        subject_id uuid NOT NULL REFERENCES knowledge.identity (id),
        reference_id text NOT NULL,
        rule_version integer NOT NULL CHECK (rule_version > 0),
        state text NOT NULL,
        evaluated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
        method text NOT NULL,
        PRIMARY KEY (claim_observation_id, decision_observation_id, rule_version, method),
        CHECK (claimant_id <> subject_id)
    );

    CREATE TABLE knowledge.graph_edge_key (
        edge_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
        source text NOT NULL, fact_kind text NOT NULL, external_id text NOT NULL,
        relationship_type text NOT NULL, publication_scope text NOT NULL DEFAULT '',
        UNIQUE (source, fact_kind, external_id, relationship_type, publication_scope)
    );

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
END;
$$;

-- The identifier belongs to the assertion. Its role determines what the
-- identifier can support. Never turn a service registration into an alias.
CREATE VIEW knowledge.organization_siren AS
SELECT entry.entity_id, entry.source, entry.source_entity_id, entry.revision, entry.observation_id,
       entry.document_id, batch.id AS batch_id, candidate.siren, detail.registry_identifiers,
       CASE detail.organization_kind WHEN 'administrative_service' THEN 'registration'
                                     WHEN 'registered_interest_organization' THEN 'identity'
                                     WHEN 'legal_unit' THEN 'register' END AS purpose
FROM read_model.projected_identity AS entry
JOIN knowledge.identity AS recorded ON recorded.id = entry.entity_id
    AND (recorded.source, recorded.kind, recorded.source_entity_id) =
        (entry.source, entry.kind, entry.source_entity_id)
JOIN ingestion.organization_observation AS detail ON detail.observation_id = entry.observation_id
    AND detail.source_entity_id = entry.source_entity_id AND detail.invalid_siret IS NOT TRUE
CROSS JOIN LATERAL (
    SELECT substr(identifier, 7) AS siren
    FROM unnest(detail.registry_identifiers) AS identifier
    WHERE identifier ~ '^siren:[0-9]{9}$' AND identifier <> 'siren:000000000'
    LIMIT 1
) AS candidate
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
    AND (batch.source, batch.revision, batch.document_id) = (entry.source, entry.revision, entry.document_id)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN LATERAL (
    SELECT proof.* FROM ingestion.public_observation AS proof
    WHERE (proof.id, proof.batch_id) = (entry.observation_id, batch.id) LIMIT 1
) AS observed ON true
WHERE entry.kind = 'organization'
  AND NOT EXISTS (
      SELECT FROM unnest(detail.registry_identifiers) AS key
      WHERE (starts_with(key, 'siren:') AND key <> 'siren:' || candidate.siren)
         OR (starts_with(key, 'siret:') AND (key !~ '^siret:[0-9]{14}$' OR substr(key, 7, 9) <> candidate.siren))
  )
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
      WHERE linked.observation_id = entry.observation_id
  )
  AND CASE detail.organization_kind
      WHEN 'administrative_service' THEN entry.source = 'dila' AND observed.assertion_kind = 'official_record'
      WHEN 'registered_interest_organization' THEN entry.source = 'lobbying'
          AND entry.source_entity_id = 'lobbying:org:SIREN:' || candidate.siren
          AND detail.registry_identifiers = ARRAY['siren:' || candidate.siren]
          AND observed.assertion_kind = 'declaration' AND observed.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND observed.external_id = entry.source_entity_id AND observed.source_record_id = observed.external_id
          AND document.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
      WHEN 'legal_unit' THEN entry.source = 'entreprises' AND entry.source_entity_id = 'entreprises:siren:' || candidate.siren
      ELSE false END
  AND (detail.organization_kind = 'legal_unit' OR (
      batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
      AND EXISTS (
          SELECT FROM knowledge.source_projection AS current
          WHERE (current.source, current.revision) = (entry.source, entry.revision)
            AND current.revision = (SELECT max(edition.revision) FROM ingestion.batch AS edition
                                    WHERE edition.source = entry.source AND edition.publication_scope = '')
      )
  ));

CREATE OR REPLACE VIEW knowledge.lobbying_siren_identity_proof AS
SELECT source, siren AS reference_id, entity_id, observation_id
FROM knowledge.organization_siren WHERE purpose = 'identity';

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_directory_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.organization_siren AS attestation
        WHERE attestation.registry_identifiers @> ARRAY['siren:' || requested_siren]
          AND attestation.siren = requested_siren AND attestation.purpose <> 'register'
    ) THEN
        RETURN true;
    END IF;
    IF to_regclass('read_model.lobbying_client_siren') IS NOT NULL THEN
        RETURN EXISTS (SELECT FROM read_model.lobbying_client_siren WHERE identifier = requested_siren);
    END IF;
    RETURN false;
END;
$$;

DO $$
BEGIN
    IF to_regclass('read_model.verified_legal_unit_registration') IS NOT NULL THEN
        RETURN;
    END IF;
    CREATE VIEW read_model.verified_legal_unit_registration AS
    SELECT unit.siren, entry.entity_id, entry.display_name, unit.legal_form, unit.activity_code,
           unit.administrative_state, unit.created_on, unit.closed_on, unit.headquarters_siret,
           proof.id AS observation_id, proof.external_id, proof.locator, entry.source, entry.revision,
           document.producer, document.external_id AS document_key, document.version AS document_version,
           document.url AS document_url, document.sha256 AS document_sha256, document.collected_at
    FROM ingestion.legal_unit_observation AS unit
    JOIN ingestion.batch AS batch ON batch.id = unit.batch_id
    JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
        (batch.source, batch.publication_scope, batch.revision)
    JOIN knowledge.scope_projection AS current ON (current.source, current.scope, current.revision) =
        (accepted.source, accepted.scope, accepted.revision)
    JOIN ingestion.document AS document ON document.id = batch.document_id
    JOIN ingestion.organization_observation AS detail ON detail.batch_id = unit.batch_id
    JOIN read_model.projected_identity AS entry ON entry.observation_id = detail.observation_id
    CROSS JOIN LATERAL (
        SELECT * FROM ingestion.public_observation AS proof
        WHERE (proof.id, proof.batch_id) = (entry.observation_id, unit.batch_id)
        LIMIT 1
    ) AS proof
    WHERE unit.outcome = 'checked' AND batch.source = 'entreprises' AND entry.source = batch.source
      AND accepted.scope = unit.siren AND entry.revision = batch.revision AND detail.siren_evidence = 'Register'
      AND detail.registry_identifiers = ARRAY['siren:' || unit.siren]
      AND entry.source_entity_id = 'entreprises:siren:' || unit.siren
      AND proof.assertion_kind = 'official_record' AND proof.locator = '$.results[0]'
      AND proof.external_id = entry.source_entity_id AND proof.source_record_id = proof.external_id
      AND document.url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || unit.siren
      AND ingestion.legal_unit_has_directory_attestation(unit.siren);
END;
$$;

-- One registered unit and one exact observation must survive both checks.
CREATE VIEW knowledge.verified_unit AS
SELECT unit.* FROM read_model.verified_legal_unit_registration AS unit
CROSS JOIN LATERAL (
    SELECT FROM knowledge.organization_siren AS anchor
    WHERE (anchor.entity_id, anchor.observation_id, anchor.siren, anchor.purpose) =
          (unit.entity_id, unit.observation_id, unit.siren, 'register')
    LIMIT 1
) AS reference
WHERE NOT EXISTS (
    SELECT FROM knowledge.reconciliation_candidates('public', 'organization',
        ARRAY[ROW('register', 'siren:' || unit.siren)::knowledge.reconciliation_block_key],
        unit.entity_id::text, 1, NULL, NULL, NULL)
);

CREATE OR REPLACE VIEW knowledge.directory_siren_identity_proof AS
SELECT source, siren AS reference_id, entity_id, observation_id FROM knowledge.verified_unit;

CREATE OR REPLACE FUNCTION knowledge.refresh_organization_registrations(requested_siren text) RETURNS void
LANGUAGE sql VOLATILE AS $$
    WITH candidates AS MATERIALIZED (
        SELECT service.entity_id AS organization_id, service.source, service.source_entity_id AS service_key,
               unit.entity_id AS legal_unit_id, unit.siren,
               service.observation_id AS organization_observation_id, unit.observation_id AS legal_unit_observation_id,
               stable.edge_id
        FROM knowledge.organization_siren AS service
        JOIN LATERAL (
            SELECT * FROM read_model.verified_legal_unit_registration WHERE siren = service.siren LIMIT 2
        ) AS unit ON true
        LEFT JOIN knowledge.graph_edge_key AS stable
          ON (stable.source, stable.fact_kind, stable.external_id, stable.relationship_type, stable.publication_scope)
             = (service.source, 'organization_registration', service.source_entity_id, 'REGISTERED_UNDER', service.siren)
        WHERE service.purpose = 'registration' AND (requested_siren IS NULL OR
              service.registry_identifiers @> ARRAY['siren:' || requested_siren] AND service.siren = requested_siren)
    ), allocated AS (
        INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type, publication_scope)
        SELECT candidate.source, 'organization_registration', candidate.service_key, 'REGISTERED_UNDER', candidate.siren
        FROM candidates AS candidate
        WHERE candidate.edge_id IS NULL
        RETURNING edge_id, source, external_id, publication_scope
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
    LEFT JOIN allocated ON (allocated.source, allocated.external_id, allocated.publication_scope)
        = (candidate.source, candidate.service_key, candidate.siren)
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

-- Preserve the documented registration while a competing register entry
-- temporarily prevents its use. Both the graph and the profile recheck it.
CREATE OR REPLACE VIEW read_model.organization_registration AS
SELECT edge.* FROM knowledge.organization_registration AS edge
JOIN knowledge.organization_siren AS service
  ON (service.entity_id, service.observation_id, service.siren, service.purpose) =
     (edge.organization_id, edge.organization_observation_id, edge.siren, 'registration')
JOIN knowledge.verified_unit AS unit ON (unit.entity_id, unit.observation_id, unit.siren) =
                                       (edge.legal_unit_id, edge.legal_unit_observation_id, edge.siren);
