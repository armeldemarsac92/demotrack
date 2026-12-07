CREATE FUNCTION ingestion.legal_unit_has_directory_attestation(requested_siren text) RETURNS boolean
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
    );
$$;

CREATE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.legal_unit_has_directory_attestation(requested_siren) OR EXISTS (
        SELECT FROM read_model.public_contract_party AS party
        WHERE party.siren = requested_siren AND party.identifier_valid
    );
$$;

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.legal_unit_has_public_attestation(requested_siren) OR EXISTS (
        SELECT FROM read_model.legal_unit_status AS legal
        WHERE legal.siren = requested_siren AND legal.outcome IN ('restricted', 'outside-scope')
          AND EXISTS (
              SELECT FROM ingestion.active_public_contract_party AS party
              CROSS JOIN LATERAL (
                  SELECT buyer_siret, buyer_identifier_valid
                  FROM ingestion.active_public_contract_evidence
                  WHERE observation_id = party.observation_id
                  LIMIT 1
              ) AS market
              WHERE party.siren = requested_siren AND party.identifier_valid
                AND (
                    NOT market.buyer_identifier_valid OR left(market.buyer_siret, 9) = requested_siren
                    OR NOT EXISTS (
                        SELECT FROM read_model.legal_unit_status AS buyer
                        WHERE buyer.siren = left(market.buyer_siret, 9)
                          AND buyer.outcome IN ('restricted', 'outside-scope')
                    )
                )
          )
    );
$$;

CREATE OR REPLACE VIEW read_model.legal_unit AS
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
CROSS JOIN LATERAL (
    SELECT id, external_id, locator
    FROM ingestion.public_observation
    WHERE id = identity.observation_id AND batch_id = batch.id
    LIMIT 1
) AS proof
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE accepted.source = 'entreprises' AND detail.outcome = 'checked'
  AND ingestion.legal_unit_has_public_attestation(detail.siren);
