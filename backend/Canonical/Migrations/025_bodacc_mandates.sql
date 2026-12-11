INSERT INTO ingestion.source (key) VALUES ('bodacc') ON CONFLICT DO NOTHING;

CREATE TABLE ingestion.bodacc_mandate_check (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    collected_at timestamptz NOT NULL,
    outcome text NOT NULL CHECK (outcome IN ('confirmed', 'no-result', 'history-incomplete')),
    siren text CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    CHECK ((outcome = 'confirmed') = (siren IS NOT NULL))
);

CREATE INDEX bodacc_mandate_position_idx
    ON ingestion.bodacc_mandate_check (position_observation_id, collected_at DESC);
CREATE INDEX bodacc_mandate_siren_idx
    ON ingestion.bodacc_mandate_check (siren) WHERE outcome = 'confirmed';

CREATE TABLE ingestion.bodacc_mandate_notice (
    batch_id uuid NOT NULL REFERENCES ingestion.bodacc_mandate_check (batch_id),
    ordinal smallint NOT NULL CHECK (ordinal BETWEEN 1 AND 2),
    document_source text GENERATED ALWAYS AS ('bodacc') STORED,
    document_id bigint NOT NULL,
    locator text NOT NULL CHECK (locator <> ''),
    nature text NOT NULL CHECK (nature IN ('official-act', 'administrative')),
    record_url text NOT NULL CHECK (record_url <> ''),
    PRIMARY KEY (batch_id, ordinal),
    UNIQUE (batch_id, document_id),
    FOREIGN KEY (document_source, document_id) REFERENCES ingestion.document (source, id)
);

CREATE VIEW ingestion.current_hatvp_bodacc_position AS
SELECT role.observation_id AS position_observation_id, role.external_id AS position_key,
       role.person_id, role.organization_id, detail.batch_id,
       person.observation_id AS person_observation_id,
       organization.observation_id AS organization_observation_id,
       declaration.observation_id AS declaration_observation_id,
       position_evidence.locator AS position_locator, declaration_evidence.locator AS declaration_locator
FROM read_model.projected_position AS role
JOIN ingestion.source AS active ON active.key = role.source AND active.revision = role.revision
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (role.source, role.revision)
JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
    AND (batch.source, batch.revision, batch.document_id) = (role.source, role.revision, role.document_id)
JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
JOIN ingestion.organization_observation AS organization ON (organization.batch_id, organization.source_entity_id)
    = (detail.batch_id, detail.organization_key)
JOIN read_model.projected_identity AS person_identity ON person_identity.entity_id = role.person_id
    AND (person_identity.observation_id, person_identity.source, person_identity.revision) =
        (person.observation_id, role.source, role.revision)
JOIN read_model.projected_identity AS organization_identity ON organization_identity.entity_id = role.organization_id
    AND (organization_identity.observation_id, organization_identity.source, organization_identity.revision) =
        (organization.observation_id, role.source, role.revision)
CROSS JOIN LATERAL (
    SELECT locator, source_record_id FROM ingestion.public_observation
    WHERE id = role.observation_id AND assertion_kind = 'declaration'
    LIMIT 1
) AS position_evidence
JOIN ingestion.observation AS filing ON (filing.batch_id, filing.external_id) = (detail.batch_id, position_evidence.source_record_id)
    AND filing.source_record_id = position_evidence.source_record_id
JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = filing.id
    AND (declaration.batch_id, declaration.person_key) = (detail.batch_id, detail.person_key)
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = declaration.observation_id AND assertion_kind = 'declaration'
    LIMIT 1
) AS declaration_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = person.observation_id AND assertion_kind = 'declaration'
      AND source_record_id = position_evidence.source_record_id
    LIMIT 1
) AS person_evidence
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = organization.observation_id AND assertion_kind = 'declaration'
      AND source_record_id = position_evidence.source_record_id
    LIMIT 1
) AS organization_evidence
WHERE role.source = 'hatvp' AND detail.position_kind = 'management'
  AND position_evidence.locator LIKE '%/participationDirigeantDto/items[%'
  AND organization.organization_kind = 'declared_organization' AND organization.sector = 'unknown'
  AND cardinality(organization.registry_identifiers) = 0
  AND NOT detail.temporal_conflict AND detail.declared_retained IS DISTINCT FROM false
  AND detail.effective_from IS NOT NULL AND detail.effective_to IS NOT NULL AND declaration.filed_value IS NOT NULL;

CREATE VIEW ingestion.verified_bodacc_mandate AS
SELECT mandate.batch_id, mandate.position_observation_id, position.position_key,
       position.person_id, position.organization_id, position.declaration_observation_id,
       position.position_locator, position.declaration_locator, mandate.siren, mandate.collected_at,
       batch.revision, batch.document_id
FROM ingestion.bodacc_mandate_check AS mandate
JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id AND batch.source = 'bodacc'
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN ingestion.current_hatvp_bodacc_position AS position ON position.position_observation_id = mandate.position_observation_id
    AND position.position_key = batch.publication_scope
WHERE mandate.outcome = 'confirmed'
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
      AND ((withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id)
        OR (withdrawal.scope = 'observation' AND withdrawal.external_id = position.position_key))
  )
  AND 2 = (
    SELECT count(DISTINCT notice.external_id)
    FROM ingestion.bodacc_mandate_notice AS proof
    JOIN ingestion.document AS notice ON notice.id = proof.document_id
    WHERE proof.batch_id = mandate.batch_id AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'bodacc'
          AND ((withdrawal.scope = 'document' AND withdrawal.external_id = notice.external_id)
            OR (withdrawal.scope = 'observation' AND withdrawal.external_id = notice.version))
    )
  );

CREATE VIEW read_model.bodacc_mandate AS
SELECT mandate.*
FROM ingestion.verified_bodacc_mandate AS mandate
WHERE NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = mandate.siren AND legal.outcome IN ('restricted', 'outside-scope')
);

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_public_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.legal_unit_has_directory_attestation(requested_siren) OR EXISTS (
        SELECT FROM read_model.public_contract_party AS party
        WHERE party.siren = requested_siren AND party.identifier_valid
    ) OR EXISTS (
        SELECT FROM read_model.bodacc_mandate AS mandate WHERE mandate.siren = requested_siren
    );
$$;

CREATE OR REPLACE FUNCTION ingestion.legal_unit_has_attestation(requested_siren text) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.legal_unit_has_public_attestation(requested_siren) OR EXISTS (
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
              WHERE party.siren = requested_siren AND party.identifier_valid
                AND (
                    NOT market.buyer_identifier_valid OR left(market.buyer_siret, 9) = requested_siren
                    OR NOT EXISTS (
                        SELECT FROM read_model.legal_unit_status AS buyer
                        WHERE buyer.siren = left(market.buyer_siret, 9)
                          AND buyer.outcome IN ('restricted', 'outside-scope')
                    )
                )
          ))
    );
$$;
