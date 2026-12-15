INSERT INTO ingestion.source (key) VALUES ('hatvp-municipal-registry') ON CONFLICT DO NOTHING;

CREATE INDEX IF NOT EXISTS hatvp_municipal_position_batch_idx ON ingestion.position_observation (batch_id, observation_id)
    WHERE municipality_code IS NOT NULL;
CREATE INDEX IF NOT EXISTS hatvp_municipal_position_code_idx ON ingestion.position_observation (municipality_code, observation_id)
    WHERE municipality_code IS NOT NULL;

CREATE TABLE IF NOT EXISTS ingestion.hatvp_municipal_code_check (
    municipality_code text PRIMARY KEY,
    checked_at timestamptz,
    siren text CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    name_key text,
    retry_after timestamptz,
    CHECK ((siren IS NULL) = (name_key IS NULL)),
    CHECK (checked_at IS NOT NULL OR (retry_after IS NOT NULL AND siren IS NULL))
);

CREATE TABLE IF NOT EXISTS ingestion.hatvp_municipal_check (
    position_observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation (observation_id),
    checked_at timestamptz NOT NULL,
    siren text CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    name_key text,
    CHECK ((siren IS NULL) = (name_key IS NULL))
);

CREATE INDEX IF NOT EXISTS hatvp_municipal_check_siren_idx ON ingestion.hatvp_municipal_check (siren) WHERE siren IS NOT NULL;

CREATE TABLE IF NOT EXISTS ingestion.hatvp_municipal_reference (
    position_observation_id bigint NOT NULL REFERENCES ingestion.hatvp_municipal_check (position_observation_id),
    nature text NOT NULL CHECK (nature IN ('municipal-archive', 'municipal-geography', 'municipal-current')),
    document_source text GENERATED ALWAYS AS ('hatvp-municipal-registry') STORED,
    document_id bigint NOT NULL,
    locator text NOT NULL CHECK (btrim(locator) <> ''),
    observed_at timestamptz NOT NULL,
    PRIMARY KEY (position_observation_id, nature),
    UNIQUE (position_observation_id, document_id),
    FOREIGN KEY (document_source, document_id) REFERENCES ingestion.document (source, id)
);

CREATE OR REPLACE VIEW ingestion.current_hatvp_municipal_mandate AS
SELECT detail.observation_id AS position_observation_id, role.external_id AS position_key,
       role.organization_id, detail.batch_id, role.revision, detail.municipality_code, detail.municipality_code_locator,
       organization.display_name AS municipality_name, organization_evidence.locator AS municipality_name_locator,
       detail.effective_from AS starts_on
FROM ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.document AS edition ON edition.id = export.document_id
JOIN ingestion.position_observation AS detail ON detail.batch_id = export.batch_id AND detail.municipality_code IS NOT NULL
JOIN read_model.projected_position AS role ON role.observation_id = detail.observation_id
    AND role.source = 'hatvp' AND role.document_id = export.document_id
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id)
    = (detail.batch_id, detail.organization_key) AND organization.organization_kind = 'declared_municipality'
    AND organization.sector = 'public'
JOIN read_model.projected_identity AS person_identity ON person_identity.entity_id = role.person_id
    AND (person_identity.observation_id, person_identity.source, person_identity.revision) =
        (person.observation_id, role.source, role.revision)
JOIN read_model.projected_identity AS organization_identity ON organization_identity.entity_id = role.organization_id
    AND (organization_identity.observation_id, organization_identity.source, organization_identity.revision) =
        (organization.observation_id, role.source, role.revision)
CROSS JOIN LATERAL (
    SELECT locator, source_record_id FROM ingestion.public_observation
    WHERE id = detail.observation_id AND assertion_kind = 'declaration' LIMIT 1
) AS position_evidence
JOIN ingestion.observation AS filing ON (filing.batch_id, filing.external_id) = (detail.batch_id, position_evidence.source_record_id)
    AND filing.source_record_id = position_evidence.source_record_id
JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = filing.id
    AND (declaration.batch_id, declaration.person_key) = (detail.batch_id, detail.person_key)
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = filing.id AND assertion_kind = 'declaration' LIMIT 1
) AS declaration_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = person.observation_id AND assertion_kind = 'declaration'
      AND source_record_id = position_evidence.source_record_id LIMIT 1
) AS person_evidence
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = organization.observation_id AND assertion_kind = 'declaration'
      AND source_record_id = position_evidence.source_record_id LIMIT 1
) AS organization_evidence
WHERE detail.position_kind = 'public_mandate' AND detail.effective_from_precision = 'day' AND NOT detail.temporal_conflict
  AND detail.municipality_code ~ '^(?:[0-9]{2}|2[AB])[0-9]{3}$' AND detail.municipality_code <> '00000'
  AND detail.effective_from >= DATE '2026-01-01'
  AND declaration.filed_value ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}'
  AND to_char(detail.effective_from, 'YYYY-MM-DD') <= left(declaration.filed_value, 10)
  AND position_evidence.locator = declaration_evidence.locator || '/general/qualiteDeclarant'
  AND organization_evidence.locator = declaration_evidence.locator || '/general/organe/labelOrgane'
  AND detail.municipality_code_locator = declaration_evidence.locator || '/general/organe/codeOrgane'
  AND NOT EXISTS (
      SELECT FROM unnest(ingestion.edition_keys('hatvp', edition.external_id, edition.version, edition.sha256, edition.url))
          AS edition_key(external_id)
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = 'hatvp'
          AND withdrawal.external_id = organization.source_entity_id || ':' || edition_key.external_id
      WHERE edition_key.external_id <> edition.external_id
  );

-- Historical graph withdrawals match a municipal edition and its stable dataset or commune key.
CREATE OR REPLACE FUNCTION ingestion.hatvp_municipal_document_is_withdrawn(document_key text, stable_key text, document_url text)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source IN ('hatvp-municipal-registry', 'hatvp') AND withdrawal.scope = 'document'
          AND (withdrawal.external_id IN (document_key, stable_key, document_url)
               OR starts_with(withdrawal.external_id, stable_key || ':'))
    );
$$;

CREATE OR REPLACE FUNCTION ingestion.hatvp_municipal_siren_is_withdrawn(siren text) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal
        WHERE withdrawal.source IN ('hatvp-municipal-registry', 'hatvp', 'entreprises') AND withdrawal.external_id IN ($1, 'entreprises:siren:' || $1)
    );
$$;

-- A newer confirmed response changes every affected mandate, including checks tied to a previous export.
CREATE OR REPLACE FUNCTION ingestion.record_hatvp_municipal_current(code text, current_siren text, current_name_key text,
    started_at timestamptz, finished_at timestamptz) RETURNS boolean LANGUAGE sql AS $$
    WITH current_result AS (
        SELECT NOT coalesce(ingestion.hatvp_municipal_siren_is_withdrawn($2), false) AS publishable
    ), recorded AS (
        INSERT INTO ingestion.hatvp_municipal_code_check AS code_check (municipality_code, checked_at, siren, name_key)
        SELECT $1, $5, CASE WHEN publishable THEN $2 END, CASE WHEN publishable THEN $3 END FROM current_result
        ON CONFLICT (municipality_code) DO UPDATE
        SET checked_at = EXCLUDED.checked_at, siren = EXCLUDED.siren, name_key = EXCLUDED.name_key, retry_after = NULL
        WHERE code_check.checked_at IS NULL OR code_check.checked_at <= $4
        RETURNING municipality_code, siren, name_key
    ), invalidated AS (
        UPDATE ingestion.hatvp_municipal_check AS check_row SET siren = NULL, name_key = NULL
        FROM recorded
        JOIN ingestion.position_observation AS mandate ON mandate.municipality_code = recorded.municipality_code
        WHERE check_row.position_observation_id = mandate.observation_id AND check_row.siren IS NOT NULL
          AND (check_row.siren, check_row.name_key) IS DISTINCT FROM (recorded.siren, recorded.name_key)
    )
    SELECT EXISTS (SELECT FROM recorded);
$$;

CREATE OR REPLACE VIEW ingestion.verified_hatvp_municipal_mandate AS
SELECT mandate.*, check_row.siren, check_row.checked_at
FROM ingestion.hatvp_municipal_check AS check_row
JOIN LATERAL (
    SELECT * FROM ingestion.current_hatvp_municipal_mandate
    WHERE position_observation_id = check_row.position_observation_id LIMIT 1
) AS mandate ON true
JOIN ingestion.hatvp_municipal_code_check AS code_check ON (code_check.municipality_code, code_check.siren, code_check.name_key) =
    (mandate.municipality_code, check_row.siren, check_row.name_key)
WHERE check_row.siren IS NOT NULL
  AND NOT ingestion.hatvp_municipal_siren_is_withdrawn(check_row.siren)
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawal
      WHERE withdrawal.source IN ('hatvp-municipal-registry', 'hatvp', 'entreprises')
        AND withdrawal.scope = 'observation' AND withdrawal.external_id = mandate.position_key
  )
  AND 3 = (
      SELECT count(*) FROM ingestion.hatvp_municipal_reference AS reference
      JOIN ingestion.document AS proof ON proof.id = reference.document_id
      WHERE reference.position_observation_id = check_row.position_observation_id
        AND NOT ingestion.hatvp_municipal_document_is_withdrawn(proof.external_id, proof.version, proof.url)
  );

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
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id;

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_directory_attestation(requested_siren text) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.organization_siren AS attestation
        WHERE attestation.registry_identifiers @> ARRAY['siren:' || requested_siren]
          AND attestation.siren = requested_siren AND attestation.purpose <> 'register'
    ) OR EXISTS (SELECT FROM read_model.lobbying_client_siren WHERE identifier = requested_siren) THEN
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

CREATE OR REPLACE VIEW read_model.hatvp_municipal_mandate AS
SELECT mandate.*, unit.entity_id AS legal_unit_id, unit.observation_id AS legal_unit_observation_id
FROM ingestion.verified_hatvp_municipal_mandate AS mandate
JOIN LATERAL (
    SELECT * FROM read_model.verified_legal_unit_registration WHERE siren = mandate.siren LIMIT 1
) AS unit ON unit.legal_form = '7210' AND unit.administrative_state = 'A' AND unit.created_on <= mandate.starts_on;

-- A registry request may have other sponsors. Retire only the ones that lost their last proof.
CREATE FUNCTION knowledge.retire_municipal_requests(affected text[]) RETURNS void
LANGUAGE plpgsql STRICT SET jit = off AS $$
BEGIN
    IF cardinality(affected) = 0 THEN RETURN; END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    UPDATE knowledge.enrichment_request AS pending
    SET outcome = 'withdrawn', next_attempt_at = NULL, lease_token = NULL, lease_expires_at = NULL
    WHERE pending.kind = 'entreprises' AND pending.request_key = ANY(affected)
      AND pending.admission_event_id IS NOT NULL AND pending.outcome IS DISTINCT FROM 'withdrawn'
      AND NOT EXISTS (
          SELECT FROM knowledge.directory_sponsor
          WHERE siren = pending.request_key AND registry_identifiers @> ARRAY['siren:' || pending.request_key]
          OFFSET 0
      );
END;
$$;

CREATE FUNCTION knowledge.recheck_municipal_proofs() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.retire_municipal_requests(array_agg(DISTINCT siren))
    FROM ingestion.hatvp_municipal_check WHERE siren IS NOT NULL;
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_municipal_withdrawal AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW WHEN (NEW.source IN ('hatvp', 'hatvp-municipal-registry', 'entreprises'))
EXECUTE FUNCTION knowledge.recheck_municipal_proofs();

CREATE TRIGGER recheck_municipal_edition AFTER UPDATE OF revision ON knowledge.source_projection
FOR EACH ROW WHEN (NEW.source = 'hatvp' AND OLD.revision <> NEW.revision)
EXECUTE FUNCTION knowledge.recheck_municipal_proofs();

-- Reuse the declaration event for checks already stored by the earlier PostgreSQL importer.
SELECT knowledge.request_legal_units(NULL, siren)
FROM (SELECT DISTINCT siren FROM ingestion.verified_hatvp_municipal_mandate) AS existing;
