INSERT INTO ingestion.source (key) VALUES ('bodacc') ON CONFLICT DO NOTHING;

CREATE TABLE IF NOT EXISTS ingestion.bodacc_mandate_check (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    request_hash text NOT NULL CHECK (request_hash ~ '^[0-9a-f]{64}$'),
    collected_at timestamptz NOT NULL,
    outcome text NOT NULL CHECK (outcome IN ('confirmed', 'no-result', 'history-incomplete')),
    siren text CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    CHECK ((outcome = 'confirmed') = (siren IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS bodacc_mandate_position_idx
    ON ingestion.bodacc_mandate_check (position_observation_id, collected_at DESC);
CREATE INDEX IF NOT EXISTS bodacc_mandate_siren_idx
    ON ingestion.bodacc_mandate_check (siren) WHERE outcome = 'confirmed';

CREATE TABLE IF NOT EXISTS ingestion.bodacc_mandate_notice (
    batch_id uuid NOT NULL REFERENCES ingestion.bodacc_mandate_check (batch_id),
    ordinal smallint NOT NULL CHECK (ordinal BETWEEN 1 AND 2),
    document_source text GENERATED ALWAYS AS ('bodacc') STORED,
    document_id bigint NOT NULL,
    verified_facts text NOT NULL CHECK (jsonb_typeof(verified_facts::jsonb) = 'object'),
    locator text NOT NULL CHECK (locator <> ''),
    nature text NOT NULL CHECK (nature IN ('official-act', 'administrative')),
    record_url text NOT NULL CHECK (record_url <> ''),
    PRIMARY KEY (batch_id, ordinal),
    UNIQUE (batch_id, document_id),
    FOREIGN KEY (document_source, document_id) REFERENCES ingestion.document (source, id)
);

-- Titles as declared to the HATVP that are eligible for BODACC mandate corroboration.
CREATE TABLE IF NOT EXISTS ingestion.bodacc_mandate_title_alias (
    normalized_title text PRIMARY KEY CHECK (normalized_title <> '' AND normalized_title = lower(btrim(normalized_title))),
    canonical_title text NOT NULL CHECK (btrim(canonical_title) <> '')
);

INSERT INTO ingestion.bodacc_mandate_title_alias (normalized_title, canonical_title) VALUES
    ('président du ca', 'Président du conseil d’administration'),
    ('président du conseil d''administration', 'Président du conseil d’administration'),
    ('président du conseil d’administration', 'Président du conseil d’administration'),
    ('présidente du ca', 'Présidente du conseil d’administration'),
    ('présidente du conseil d''administration', 'Présidente du conseil d’administration'),
    ('présidente du conseil d’administration', 'Présidente du conseil d’administration'),
    ('président du directoire', 'Président du directoire'),
    ('présidente du directoire', 'Présidente du directoire'),
    ('directeur général', 'Directeur général'),
    ('directrice générale', 'Directrice générale'),
    ('président', 'Président'),
    ('présidente', 'Présidente')
ON CONFLICT DO NOTHING;

ANALYZE ingestion.bodacc_mandate_title_alias;

CREATE INDEX IF NOT EXISTS projected_hatvp_position_external_idx ON read_model.projected_position (external_id)
    WHERE source = 'hatvp';

-- Use immutable typed inputs so a completed check can survive replacement of the HATVP export.
CREATE OR REPLACE VIEW ingestion.hatvp_bodacc_request AS
SELECT detail.observation_id AS position_observation_id, position.external_id AS position_key,
       detail.batch_id, batch.revision, batch.document_id, position.source_record_id,
       person.observation_id AS person_observation_id,
       organization.observation_id AS organization_observation_id,
       declaration.observation_id AS declaration_observation_id,
       position.locator AS position_locator, filing.locator AS declaration_locator,
       encode(sha256(convert_to(jsonb_build_array(
           person.given_name, person.family_name, organization.display_name, detail.title,
           detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision,
           position.source_record_id, declaration.provider_id, declaration.provider_version,
           declaration.declaration_kind, declaration.filed_value, declaration.filed_precision
       )::text, 'UTF8')), 'hex') AS request_hash
FROM ingestion.position_observation AS detail
JOIN ingestion.observation AS position ON position.id = detail.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id AND batch.source = 'hatvp'
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.person_observation WHERE (batch_id, source_entity_id) = (detail.batch_id, detail.person_key)
    LIMIT 1
) AS person
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.organization_observation
    WHERE (batch_id, source_entity_id) = (detail.batch_id, detail.organization_key) LIMIT 1
) AS organization
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.observation WHERE (batch_id, external_id) = (detail.batch_id, position.source_record_id)
    LIMIT 1
) AS filing
JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = filing.id
    AND (declaration.batch_id, declaration.person_key) = (detail.batch_id, detail.person_key)
WHERE filing.source_record_id = position.source_record_id AND detail.position_kind = 'management'
  AND position.assertion_kind = 'declaration' AND position.visibility = 'public'
  AND filing.assertion_kind = 'declaration' AND filing.visibility = 'public'
  AND position.locator LIKE '%/participationDirigeantDto/items[%'
  AND organization.organization_kind = 'declared_organization' AND organization.sector = 'unknown'
  AND cardinality(organization.registry_identifiers) = 0
  AND NOT detail.temporal_conflict AND detail.declared_retained IS DISTINCT FROM false
  AND detail.effective_from IS NOT NULL AND detail.effective_from_precision IS NOT NULL
  AND detail.effective_to IS NOT NULL AND detail.effective_to_precision IS NOT NULL
  AND declaration.filed_value IS NOT NULL AND declaration.filed_precision IS NOT NULL;

-- Check the two projected identities by their exact keys once the position is known.
CREATE OR REPLACE VIEW ingestion.current_hatvp_bodacc_position AS
SELECT request.position_observation_id, request.position_key,
       role.person_id, role.organization_id, request.batch_id,
       request.person_observation_id, request.organization_observation_id, request.declaration_observation_id,
       request.position_locator, request.declaration_locator, request.request_hash
FROM ingestion.hatvp_bodacc_request AS request
JOIN ingestion.current_hatvp_parliament_export AS export
    ON (export.batch_id, export.document_id) = (request.batch_id, request.document_id)
CROSS JOIN LATERAL (
    SELECT person_id, organization_id, source, revision
    FROM read_model.projected_position
    WHERE observation_id = request.position_observation_id AND source = 'hatvp'
      AND external_id = request.position_key
      AND (revision, document_id) = (request.revision, request.document_id)
    LIMIT 1
) AS role
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.projected_identity
    WHERE entity_id = role.person_id AND (observation_id, source, revision) =
        (request.person_observation_id, role.source, role.revision)
    LIMIT 1
) AS person_identity
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.projected_identity
    WHERE entity_id = role.organization_id AND (observation_id, source, revision) =
        (request.organization_observation_id, role.source, role.revision)
    LIMIT 1
) AS organization_identity
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.position_observation_id LIMIT 1
) AS position_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.declaration_observation_id LIMIT 1
) AS declaration_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.person_observation_id AND assertion_kind = 'declaration'
      AND source_record_id = request.source_record_id
    LIMIT 1
) AS person_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = request.organization_observation_id AND assertion_kind = 'declaration'
      AND source_record_id = request.source_record_id
    LIMIT 1
) AS organization_evidence;

-- A correction invalidates the same announcement wherever it supports a claim, across editions.
CREATE OR REPLACE FUNCTION ingestion.bodacc_notice_withdrawn(notice_key text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal AS w
        WHERE w.source IN ('bodacc', 'hatvp-bodacc') AND w.scope IN ('document', 'observation')
          AND (w.external_id = notice_key OR EXISTS (
              SELECT FROM ingestion.document AS d
              WHERE d.source = 'bodacc' AND d.external_id = notice_key
                AND (w.external_id IN (d.version, d.sha256, 'bodacc:' || notice_key)
                  OR w.external_id = ANY(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url)))
          ))
    );
$$;

-- Recheck just the cited reading, including its conversion generation and exact input.
CREATE FUNCTION ingestion.bodacc_reading_is_current(notice_key text, reading jsonb) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM knowledge.document_normalized_facts AS facts
        JOIN ingestion.document AS input ON input.id = facts.document_id
        WHERE facts.document_id = (reading->>'documentId')::bigint
          AND facts.attempt_id = (reading->>'attemptId')::uuid
          AND facts.input_sha256 = reading->>'inputSha256'
          AND encode(sha256(convert_to(facts.facts::text, 'UTF8')), 'hex') = reading->>'factsSha256'
          AND (input.source, input.external_id) = ('bodacc', notice_key)
    );
END;
$$;

-- Locate the current position by its indexed source key before reading its declaration.
CREATE OR REPLACE VIEW ingestion.verified_bodacc_mandate AS
SELECT mandate.batch_id, position.position_observation_id, batch.publication_scope AS position_key,
       position.person_id, position.organization_id, position.declaration_observation_id,
       position.position_locator, position.declaration_locator, mandate.siren, mandate.collected_at,
       batch.revision, batch.document_id, mandate.position_observation_id AS checked_position_observation_id,
       mandate.request_hash
FROM ingestion.bodacc_mandate_check AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id AND batch.source = 'bodacc'
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN LATERAL (
    SELECT current.* FROM read_model.projected_position AS seed
    CROSS JOIN LATERAL (
        SELECT proof.* FROM ingestion.current_hatvp_bodacc_position AS proof
        WHERE proof.position_observation_id = seed.observation_id
          AND proof.position_key = batch.publication_scope AND proof.request_hash = mandate.request_hash
        LIMIT 1
    ) AS current
    WHERE seed.source = 'hatvp' AND seed.external_id = batch.publication_scope
    LIMIT 1
) AS position ON true
WHERE mandate.outcome = 'confirmed'
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal WHERE source IN ('bodacc', 'hatvp-bodacc')
        AND scope = 'observation' AND external_id = position.position_key
  )
  AND 2 = (
      SELECT count(DISTINCT notice.external_id)
      FROM ingestion.bodacc_mandate_notice AS proof
      CROSS JOIN LATERAL (SELECT external_id FROM ingestion.document WHERE id = proof.document_id LIMIT 1) AS notice
      WHERE proof.batch_id = mandate.batch_id AND NOT ingestion.bodacc_notice_withdrawn(notice.external_id)
        AND coalesce(ingestion.bodacc_reading_is_current(
            notice.external_id, proof.verified_facts::jsonb -> 'reading'), true)
  );

CREATE OR REPLACE VIEW read_model.bodacc_mandate AS
SELECT batch_id, position_observation_id, position_key, person_id, organization_id, declaration_observation_id,
       position_locator, declaration_locator, siren, collected_at, revision, document_id
FROM ingestion.verified_bodacc_mandate AS mandate
WHERE NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = mandate.siren AND legal.outcome IN ('restricted', 'outside-scope')
);

CREATE FUNCTION ingestion.bodacc_private_sector(edition uuid) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT 2 = (SELECT count(*) FROM ingestion.bodacc_mandate_notice AS notice
                WHERE notice.batch_id = edition
                  AND (lower(notice.verified_facts::jsonb #>> '{verifiedFacts,legalForm}') ~ '^société d[''’]exercice libéral( |$)'
                       OR lower(notice.verified_facts::jsonb #>> '{verifiedFacts,legalForm}') ~ '^société coopérative (ouvrière|et participative) '));
$$;

CREATE OR REPLACE FUNCTION read_model.career_bodacc_identity(position_id bigint)
RETURNS TABLE (siren text, private_sector boolean) LANGUAGE plpgsql STABLE STRICT ROWS 1 SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    requested_scope text := (
        SELECT position.external_id FROM read_model.projected_position AS position
        WHERE position.observation_id = position_id AND position.source = 'hatvp'
    );
BEGIN
    RETURN QUERY
    SELECT mandate.siren,
           ingestion.bodacc_private_sector(mandate.batch_id)
    FROM read_model.bodacc_mandate AS mandate
    WHERE (mandate.position_key, mandate.position_observation_id) = (requested_scope, position_id)
    LIMIT 1;
END;
$$;

CREATE OR REPLACE VIEW knowledge.directory_sponsor AS
SELECT source, batch_id, document_id, observation_id, siren, registry_identifiers, 20 AS priority
FROM knowledge.organization_siren WHERE purpose IN ('registration', 'identity')
UNION ALL
SELECT 'lobbying', batch_id, document_id, observation_id, identifier, ARRAY['siren:' || identifier], 15
FROM read_model.lobbying_client_siren
UNION ALL
SELECT 'decp', party.batch_id, party.document_id, party.observation_id, party.siren,
       ARRAY['siren:' || party.siren], 10
FROM ingestion.contract_party_status AS party
WHERE party.identifier_valid AND party.siren IS NOT NULL AND party.allowed
  -- A non-public response can be renewed on an existing request. Never discover other firms through a restricted buyer.
  AND (NOT party.restricted OR EXISTS (
      SELECT FROM knowledge.enrichment_request AS request
      WHERE request.kind = 'entreprises' AND request.request_key = party.siren
        AND (request.admission_event_id IS NOT NULL OR request.outcome IN ('restricted', 'outside-scope'))
  ))
  AND NOT EXISTS (
      SELECT FROM ingestion.observation_document AS linked
      JOIN ingestion.document AS document ON document.id = linked.document_id
      WHERE linked.observation_id = party.observation_id AND document.source <> 'decp'
  )
UNION ALL
SELECT 'hatvp', mandate.batch_id, batch.document_id, mandate.position_observation_id,
       mandate.siren, ARRAY['siren:' || mandate.siren], 30
FROM ingestion.verified_hatvp_municipal_mandate AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id
UNION ALL
SELECT 'bodacc', batch_id, document_id, position_observation_id, siren, ARRAY['siren:' || siren], 20
FROM ingestion.verified_bodacc_mandate;

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_directory_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.organization_siren AS attestation
        WHERE attestation.registry_identifiers @> ARRAY['siren:' || requested_siren]
          AND attestation.siren = requested_siren AND attestation.purpose <> 'register'
    ) OR EXISTS (SELECT FROM read_model.lobbying_client_siren WHERE identifier = requested_siren) THEN
        RETURN true;
    END IF;
    IF EXISTS (SELECT FROM ingestion.bodacc_mandate_check WHERE siren = requested_siren)
       AND EXISTS (SELECT FROM ingestion.verified_bodacc_mandate WHERE siren = requested_siren) THEN
        RETURN true;
    END IF;
    IF NOT EXISTS (SELECT FROM ingestion.hatvp_municipal_check WHERE siren = requested_siren) THEN
        RETURN false;
    END IF;
    -- The declaration may sponsor a check. Only an active commune at the start of the mandate can be shown.
    RETURN EXISTS (
        SELECT FROM ingestion.verified_hatvp_municipal_mandate AS mandate
        JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope) = ('entreprises', mandate.siren)
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
            = (accepted.source, accepted.scope, accepted.revision)
        JOIN ingestion.legal_unit_observation AS unit ON (unit.batch_id, unit.siren) = (batch.id, mandate.siren)
        WHERE mandate.siren = requested_siren AND unit.outcome = 'checked' AND unit.legal_form = '7210'
          AND unit.administrative_state = 'A' AND unit.created_on <= mandate.starts_on
    );
END;
$$;

CREATE VIEW ingestion.eligible_bodacc_mandate AS
SELECT mandate.position_key, role.observation_id AS position_observation_id,
       mandate.batch_id, mandate.request_hash, person.given_name, person.family_name,
       organization.display_name AS organization_name, title_alias.canonical_title AS title,
       bounds.from_day, bounds.through_day,
       to_char(role.effective_from, CASE role.effective_from_precision
           WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS declared_start,
       to_char(role.effective_to, CASE role.effective_to_precision
           WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS declared_end
FROM ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.position_observation AS role ON role.batch_id = export.batch_id AND role.position_kind = 'management'
JOIN ingestion.bodacc_mandate_title_alias AS title_alias ON title_alias.normalized_title = lower(btrim(role.title))
CROSS JOIN LATERAL (
    SELECT * FROM ingestion.current_hatvp_bodacc_position AS candidate
    WHERE candidate.position_observation_id = role.observation_id LIMIT 1
) AS mandate
JOIN ingestion.person_observation AS person ON person.observation_id = mandate.person_observation_id
JOIN ingestion.organization_observation AS organization ON organization.observation_id = mandate.organization_observation_id
JOIN ingestion.declaration_observation AS filing ON filing.observation_id = mandate.declaration_observation_id
CROSS JOIN LATERAL (
    SELECT CASE filing.filed_precision
        WHEN 'year' THEN filing.filed_value || '-01-01'
        WHEN 'month' THEN filing.filed_value || '-01'
        WHEN 'day' THEN filing.filed_value
        WHEN 'second' THEN left(filing.filed_value, 10)
    END AS filed_day
) AS declared
CROSS JOIN LATERAL (
    SELECT CASE role.effective_from_precision
        WHEN 'year' THEN make_date(extract(year FROM role.effective_from)::integer, 12, 31)
        WHEN 'month' THEN (date_trunc('month', role.effective_from::timestamp) + interval '1 month' - interval '1 day')::date
        ELSE role.effective_from
    END AS from_day,
    CASE WHEN declared.filed_day ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' AND pg_input_is_valid(declared.filed_day, 'date')
        THEN least(role.effective_to, declared.filed_day::date)
    END AS through_day
) AS bounds
WHERE role.effective_from_precision IS NOT NULL AND role.effective_to_precision IS NOT NULL
  AND btrim(person.given_name) <> '' AND btrim(person.family_name) <> '' AND btrim(organization.display_name) <> ''
  AND bounds.from_day > DATE '0001-01-01' AND bounds.from_day < bounds.through_day AND bounds.through_day <= (statement_timestamp() AT TIME ZONE 'UTC')::date;

-- An unchanged filing keeps its own deadline. A different input cancels the previous lease.
CREATE FUNCTION knowledge.request_bodacc_mandates() RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH eligible AS MATERIALIZED (
        SELECT p.position_key, e.event_id, e.revision, decode(p.request_hash, 'hex') AS fingerprint
        FROM ingestion.eligible_bodacc_mandate AS p
        JOIN events.event_journal AS e ON e.import_id = p.batch_id
        WHERE NOT EXISTS (
            SELECT FROM ingestion.withdrawal AS w WHERE w.source IN ('bodacc', 'hatvp-bodacc')
              AND w.scope = 'observation' AND w.external_id = p.position_key
        )
    ), retired AS (
        UPDATE knowledge.enrichment_request AS old
        SET outcome = 'withdrawn', next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL
        WHERE old.kind = 'bodacc' AND old.outcome IS DISTINCT FROM 'withdrawn'
          AND NOT EXISTS (SELECT FROM eligible WHERE position_key = old.request_key)
    )
    INSERT INTO knowledge.enrichment_request AS old
        (kind, request_key, input_revision, priority, next_attempt_at, documentary_input, admission_event_id)
    SELECT 'bodacc', position_key, revision, 20, statement_timestamp(), fingerprint, event_id FROM eligible
    ON CONFLICT (kind, request_key) DO UPDATE
    SET input_revision = EXCLUDED.input_revision, admission_event_id = EXCLUDED.admission_event_id,
        documentary_input = EXCLUDED.documentary_input, lease_token = NULL, lease_expires_at = NULL,
        attempts = 0, continuation = NULL,
        next_attempt_at = CASE WHEN old.outcome IS DISTINCT FROM 'withdrawn'
            AND (old.documentary_input = EXCLUDED.documentary_input OR
                 old.documentary_input IS NULL AND old.input_revision = EXCLUDED.input_revision)
            THEN old.next_attempt_at ELSE EXCLUDED.next_attempt_at END,
        outcome = CASE WHEN old.outcome IS DISTINCT FROM 'withdrawn'
            AND (old.documentary_input = EXCLUDED.documentary_input OR
                 old.documentary_input IS NULL AND old.input_revision = EXCLUDED.input_revision)
            THEN old.outcome END
    WHERE old.admission_event_id IS DISTINCT FROM EXCLUDED.admission_event_id
       OR old.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input OR old.outcome = 'withdrawn';
$$;

CREATE TABLE IF NOT EXISTS knowledge.corporate_mandate_organization (
    position_observation_id bigint PRIMARY KEY REFERENCES knowledge.position (observation_id),
    position_key text NOT NULL UNIQUE,
    mandate_batch_id uuid NOT NULL REFERENCES ingestion.bodacc_mandate_check (batch_id),
    siren text NOT NULL CHECK (ingestion.is_valid_siren(siren)),
    legal_unit_id uuid NOT NULL REFERENCES knowledge.identity (id),
    legal_unit_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id)
);

CREATE OR REPLACE FUNCTION read_model.has_company_mandate(employer uuid) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM read_model.projected_position AS role
        JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('bodacc', role.external_id)
        WHERE role.organization_id = employer AND role.source = 'hatvp' AND EXISTS (
            SELECT FROM ingestion.verified_bodacc_mandate AS mandate
            WHERE (mandate.position_key, mandate.position_observation_id) = (scope.scope, role.observation_id)
        )
    );
END;
$$;

CREATE OR REPLACE FUNCTION read_model.corporate_mandate_organization_is_public(binding knowledge.corporate_mandate_organization)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan AS $$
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

CREATE OR REPLACE FUNCTION knowledge.refresh_corporate_mandate_organizations(requested_position text, requested_siren text)
RETURNS void LANGUAGE sql SET jit = off AS $$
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

CREATE OR REPLACE VIEW read_model.corporate_mandate_organization AS
SELECT * FROM knowledge.corporate_mandate_organization AS binding
WHERE read_model.corporate_mandate_organization_is_public(binding);

CREATE OR REPLACE VIEW read_model.corporate_mandate_graph_edge AS
SELECT edge.edge_id, edge.from_id, binding.legal_unit_id AS to_id, edge.relationship_type,
       edge.fact_kind, edge.observation_id, edge.source, edge.revision, edge.title, edge.effective_from,
       edge.effective_to, edge.effective_from_precision, edge.effective_to_precision, edge.observed_on,
       edge.assertion_kind, edge.locator, edge.document_id
FROM read_model.graph_edge AS edge
JOIN read_model.corporate_mandate_organization AS binding ON binding.position_observation_id = edge.observation_id
WHERE edge.source = 'hatvp' AND edge.fact_kind = 'position' AND edge.relationship_type = 'MANAGES'
  AND CASE WHEN binding.position_observation_id IS NOT NULL THEN read_model.ordinary_graph_edge_is_public(edge) END;

CREATE OR REPLACE VIEW read_model.corporate_mandate_graph_proof AS
SELECT edge.edge_id, edge.from_id, edge.to_id, edge.observation_id AS claim_observation_id,
       binding.legal_unit_observation_id, binding.mandate_batch_id
FROM read_model.corporate_mandate_graph_edge AS edge
JOIN knowledge.corporate_mandate_organization AS binding ON binding.position_observation_id = edge.observation_id;

-- The restored graph already replaces the declared endpoint when a public registration exists.
DO $$
BEGIN
    IF to_regclass('read_model.consolidated_graph_position') IS NULL THEN
        -- The new endpoint is a registered unit. Bind its exact identifier before checking its sponsors.
        CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
         RETURNS TABLE(entity_id uuid, kind text, display_name text)
         LANGUAGE plpgsql
         STABLE STRICT ROWS 1
        AS $node$
            DECLARE
                resolved uuid;
            BEGIN
                IF EXISTS (
                    SELECT FROM knowledge.identity_candidate AS link WHERE link.claimant_id = requested_id
                      AND (link.method, link.rule_version, link.state) = ('exact_legal_unit_siren', 1, 'confirmed')
                ) THEN
                    SELECT (array_agg(binding.alias_id))[1] INTO resolved
                    FROM read_model.lobbying_legal_unit_identity_evidence AS binding
                    WHERE binding.canonical_id = requested_id HAVING count(*) = 1;
                END IF;
                RETURN QUERY
                SELECT item.entity_id, item.kind, item.display_name
                FROM read_model.identity AS item
                JOIN knowledge.published_revision AS published USING (source, revision)
                WHERE item.entity_id = coalesce(resolved, read_model.directory_visible_anchor(requested_id))
                  AND published.visible LIMIT 1;
                IF NOT FOUND THEN
                    RETURN QUERY
                    SELECT unit.entity_id, 'organization'::text, unit.display_name
                    FROM knowledge.verified_unit AS unit
                    WHERE unit.entity_id = requested_id AND unit.siren = (
                        SELECT right(entry.source_entity_id, 9) FROM read_model.projected_identity AS entry
                        WHERE entry.entity_id = requested_id
                    );
                END IF;
            END;
            $node$;

        CREATE OR REPLACE VIEW read_model.graph_relation AS
        SELECT e.*, e.relationship_type AS public_type, false AS corroborates
        FROM read_model.graph_edge AS e
        WHERE read_model.ordinary_graph_edge_is_public(e)
          AND NOT EXISTS (
              SELECT FROM read_model.secondary_document_position AS s
              WHERE e.fact_kind = 'position' AND s.observation_id = e.observation_id
          )
          AND NOT EXISTS (
              SELECT FROM read_model.corporate_mandate_organization AS binding
              WHERE e.relationship_type = 'MANAGES' AND binding.position_observation_id = e.observation_id
          );
    END IF;
END;
$$;

CREATE FUNCTION knowledge.recheck_corporate_proofs() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    edition uuid;
    claim text;
    target text;
    affected text[];
BEGIN
    IF TG_TABLE_SCHEMA = 'events' THEN
        SELECT import_id INTO STRICT edition FROM events.event_journal WHERE event_id = NEW.event_id;
        IF EXISTS (SELECT FROM ingestion.current_hatvp_parliament_export WHERE batch_id = edition) THEN
            PERFORM knowledge.request_bodacc_mandates();
            SELECT array_agg(DISTINCT siren) INTO affected FROM ingestion.bodacc_mandate_check WHERE siren IS NOT NULL;
        ELSIF EXISTS (SELECT FROM ingestion.bodacc_mandate_check WHERE batch_id = edition) THEN
            SELECT b.publication_scope, m.siren INTO claim, target FROM ingestion.bodacc_mandate_check AS m
            JOIN ingestion.batch AS b ON b.id = m.batch_id WHERE m.batch_id = edition;
            SELECT array_agg(DISTINCT m.siren) INTO affected FROM ingestion.bodacc_mandate_check AS m
            JOIN ingestion.batch AS b ON b.id = m.batch_id WHERE b.publication_scope = claim AND m.siren IS NOT NULL;
        ELSE
            SELECT siren INTO target FROM ingestion.legal_unit_observation WHERE batch_id = edition;
            IF target IS NULL OR NOT EXISTS (
                SELECT FROM ingestion.bodacc_mandate_check WHERE siren = target AND outcome = 'confirmed'
            ) THEN RETURN NULL; END IF;
            PERFORM knowledge.refresh_corporate_mandate_organizations(NULL, target);
            RETURN NULL;
        END IF;
    ELSE
        -- A version withdrawal must reach all excerpts and other editions of this announcement.
        IF NEW.source IN ('bodacc', 'hatvp-bodacc') THEN
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT DISTINCT 'bodacc', 'document', d.external_id
            FROM ingestion.document AS d
            WHERE d.source = 'bodacc' AND d.external_id ~ '^[ABC][0-9]+$'
              AND (NEW.external_id IN (d.version, d.sha256, 'bodacc:' || d.external_id)
                OR NEW.external_id = ANY(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url)))
              AND (NEW.source, NEW.scope, NEW.external_id) <> ('bodacc', 'document', d.external_id)
            ON CONFLICT DO NOTHING;
        END IF;
        SELECT array_agg(DISTINCT siren) INTO affected FROM ingestion.bodacc_mandate_check WHERE siren IS NOT NULL;
    END IF;
    IF affected IS NOT NULL THEN
        PERFORM knowledge.retire_municipal_requests(affected);
        IF edition IS NOT NULL THEN
            PERFORM knowledge.request_legal_units(NULL, siren) FROM unnest(affected) AS siren;
        END IF;
        PERFORM knowledge.refresh_corporate_mandate_organizations(claim, NULL);
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_corporate_projection AFTER INSERT ON events.consumer_receipts
FOR EACH ROW WHEN (NEW.applied_projection_generation IS NOT NULL)
EXECUTE FUNCTION knowledge.recheck_corporate_proofs();

CREATE TRIGGER recheck_corporate_withdrawal AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW WHEN (NEW.source IN ('hatvp', 'bodacc', 'hatvp-bodacc'))
EXECUTE FUNCTION knowledge.recheck_corporate_proofs();

SELECT knowledge.request_bodacc_mandates();
SELECT knowledge.refresh_corporate_mandate_organizations(NULL, NULL);
SELECT knowledge.request_legal_units(NULL, siren)
FROM (SELECT DISTINCT siren FROM ingestion.verified_bodacc_mandate) AS sponsors;
