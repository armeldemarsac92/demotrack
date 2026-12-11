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

CREATE FUNCTION ingestion.legal_unit_has_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.organization_observation AS organization
        JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
            AND batch.source IN ('dila', 'lobbying')
        JOIN ingestion.source AS active ON active.key = batch.source AND active.revision = batch.revision
        JOIN ingestion.public_observation AS proof ON proof.id = organization.observation_id
        WHERE organization.registry_identifiers @> ARRAY['siren:' || requested_siren]
          AND proof.assertion_kind IN ('official_record', 'declaration')
    ) OR EXISTS (
        SELECT FROM ingestion.public_contract_party AS party
        CROSS JOIN LATERAL (
            SELECT 1 FROM ingestion.active_public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
        ) AS visible
        WHERE party.siren = requested_siren AND party.identifier_valid
          AND (party.modification_key IS NULL OR EXISTS (
              SELECT FROM ingestion.active_public_contract_modification
              WHERE observation_id = party.observation_id AND modification_key = party.modification_key
          ))
    );
$$;

CREATE VIEW read_model.legal_unit_status AS
SELECT detail.siren, detail.outcome
FROM ingestion.source_scope AS accepted
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.legal_unit_observation AS detail ON detail.batch_id = batch.id AND detail.siren = accepted.scope
WHERE accepted.source = 'entreprises';

CREATE VIEW read_model.legal_unit AS
SELECT detail.siren, identity.entity_id, identity.display_name, detail.legal_form, detail.activity_code,
       detail.administrative_state, detail.created_on, detail.closed_on, detail.headquarters_siret,
       proof.id AS observation_id, proof.external_id, proof.locator, batch.source, batch.revision,
       document.producer, document.external_id AS document_key, document.version AS document_version,
       document.url AS document_url, document.sha256 AS document_sha256, document.collected_at
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
    = (published.source, published.scope, published.revision)
JOIN ingestion.legal_unit_observation AS detail ON detail.batch_id = batch.id AND detail.siren = accepted.scope
JOIN read_model.projected_identity AS identity ON identity.source = batch.source AND identity.revision = batch.revision
    AND identity.kind = 'organization' AND identity.source_entity_id = 'entreprises:siren:' || detail.siren
JOIN ingestion.public_observation AS proof ON proof.id = identity.observation_id AND proof.batch_id = batch.id
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE accepted.source = 'entreprises' AND detail.outcome = 'checked'
  AND ingestion.legal_unit_has_attestation(detail.siren);
