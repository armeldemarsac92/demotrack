-- Keep native withdrawal keys apart from the canonical contract. This
-- backfill leaves the observations, their indexes and their versions intact.
CREATE TABLE ingestion.public_contract_withdrawal_alias (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.public_contract_observation ON DELETE CASCADE,
    buyer_identifier_key text NOT NULL CHECK (btrim(buyer_identifier_key) <> ''),
    legacy_document_key text
);

INSERT INTO ingestion.public_contract_withdrawal_alias
SELECT contract.observation_id, 'decp:organization:siret:' || contract.buyer_siret,
       ingestion.legacy_public_document_key(document.source, document.external_id, document.version, document.sha256)
FROM ingestion.public_contract_observation contract
JOIN ingestion.batch batch ON batch.id = contract.batch_id
JOIN ingestion.document document ON document.id = batch.document_id;

ALTER TABLE ingestion.public_contract_observation
    DROP CONSTRAINT public_contract_observation_contract_key_check,
    DROP CONSTRAINT public_contract_observation_version_key_check,
    ADD CHECK (contract_key ~ '^[^:]+:contract:[0-9]{14}:[0-9a-f]{64}$'),
    ADD CHECK (version_key ~ '^[^:]+:contract:[0-9]{14}:[0-9a-f]{64}:[0-9a-f]{64}$');

-- The adapter supplies the native identifier alias, as it already does for the occurrence.
ALTER TABLE ingestion.public_contract_party
    ALTER COLUMN identifier_key DROP EXPRESSION,
    ALTER COLUMN identifier_key SET NOT NULL,
    ADD CHECK (btrim(identifier_key) <> '');

CREATE INDEX public_contract_party_proof_key_idx ON ingestion.public_contract_party (batch_id, observation_key);

CREATE OR REPLACE VIEW ingestion.active_public_contract_evidence AS
SELECT contract.observation_id, contract.batch_id, contract.contract_key, contract.version_key, contract.market_id,
       contract.buyer_siret, contract.buyer_identifier_valid, contract.provider, contract.nature, contract.subject,
       contract.cpv, contract.procedure, contract.notification_date, contract.publication_date, contract.amount,
       contract.duration_months, evidence.locator, effective.id AS document_id, batch.publication_scope, batch.revision,
       evidence.external_id AS observation_key
FROM ingestion.public_contract_observation AS contract
JOIN ingestion.public_contract_withdrawal_alias AS alias USING (observation_id)
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id
CROSS JOIN LATERAL (
    SELECT FROM ingestion.source_scope AS accepted
    JOIN knowledge.scope_projection AS published USING (source, scope, revision)
    WHERE (accepted.source, accepted.scope, accepted.revision)
        = (batch.source, batch.publication_scope, batch.revision)
    LIMIT 1
) AS current
JOIN ingestion.public_observation AS evidence ON (evidence.id, evidence.batch_id) = (contract.observation_id, contract.batch_id)
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = contract.observation_id
JOIN ingestion.document AS effective ON (effective.id, effective.source) =
    (coalesce(linked.document_id, batch.document_id), batch.source)
WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = effective.id)
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = batch.source
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          contract.version_key, alias.buyer_identifier_key
      )
);

CREATE OR REPLACE VIEW ingestion.active_public_contract_modification AS
SELECT modification.*
FROM ingestion.public_contract_modification AS modification
JOIN ingestion.active_public_contract_evidence AS contract ON contract.observation_id = modification.observation_id
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = batch.source
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          modification.modification_key, contract.contract_key || ':modification:' || modification.number,
          contract.observation_key || ':modification:' || modification.modification_ordinal
      )
);

CREATE OR REPLACE VIEW ingestion.active_public_contract_party AS
SELECT party.*, evidence.document_id, evidence.buyer_siret, evidence.buyer_identifier_valid
FROM ingestion.public_contract_party AS party
JOIN ingestion.active_public_contract_evidence AS evidence USING (observation_id, batch_id)
JOIN ingestion.batch AS batch ON batch.id = party.batch_id
LEFT JOIN ingestion.public_contract_modification AS modification
    ON (modification.observation_id, modification.modification_key) = (party.observation_id, party.modification_key)
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = batch.source
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          party.observation_key, party.identifier_key, party.modification_key,
          party.contract_key || ':modification:' || modification.number,
          evidence.observation_key || ':modification:' || modification.modification_ordinal
      )
);

CREATE OR REPLACE VIEW ingestion.contract_party_status AS
WITH unavailable AS MATERIALIZED (
    SELECT siren FROM read_model.legal_unit_status WHERE outcome IN ('restricted', 'outside-scope')
)
SELECT party.*, link.allowed, EXISTS (SELECT FROM unavailable WHERE siren = party.siren) AS restricted
FROM ingestion.active_public_contract_party AS party
JOIN ingestion.batch AS batch ON batch.id = party.batch_id
JOIN ingestion.public_contract_withdrawal_alias AS alias ON alias.observation_id = party.observation_id
CROSS JOIN LATERAL (
    SELECT NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS retired
        WHERE retired.source = batch.source AND retired.scope = 'observation'
          AND retired.external_id IN (party.siren, party.identifier_key || ':' || alias.legacy_document_key)
    ) AS allowed OFFSET 0
) AS link
WHERE NOT party.buyer_identifier_valid OR party.siren = left(party.buyer_siret, 9)
   OR NOT EXISTS (SELECT FROM unavailable WHERE siren = left(party.buyer_siret, 9));

CREATE OR REPLACE VIEW knowledge.contract_contribution AS
SELECT batch.source, party.batch_id, coalesce(linked.document_id, party.document_id) AS document_id,
       party.observation_id, party.siren, ARRAY['siren:' || party.siren] AS registry_identifiers, 10 AS priority,
       NOT party.restricted OR EXISTS (
           SELECT FROM knowledge.enrichment_request AS request
           WHERE request.kind = 'entreprises' AND request.request_key = party.siren
             AND (request.admission_event_id IS NOT NULL OR request.outcome IN ('restricted', 'outside-scope'))
       ) AS can_request,
       NOT party.restricted AS can_publish,
       true AS can_review_rne, true AS on_buyer_change
FROM ingestion.contract_party_status AS party
JOIN ingestion.batch AS batch ON batch.id = party.batch_id
LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = party.observation_id
WHERE party.identifier_valid AND party.siren IS NOT NULL AND party.allowed;
