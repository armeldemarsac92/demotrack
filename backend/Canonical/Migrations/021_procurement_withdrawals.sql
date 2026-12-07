INSERT INTO ingestion.withdrawal (source, scope, external_id, recorded_at)
SELECT 'decp', 'observation', contract.version_key || ':' || batch.publication_scope || ':' || evidence.locator,
       withdrawal.recorded_at
FROM ingestion.withdrawal AS withdrawal
JOIN ingestion.observation AS evidence ON evidence.external_id = withdrawal.external_id
JOIN ingestion.public_contract_observation AS contract ON contract.observation_id = evidence.id
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id
WHERE withdrawal.source = 'decp' AND withdrawal.scope = 'observation'
ON CONFLICT DO NOTHING;

UPDATE ingestion.observation AS evidence
SET external_id = contract.version_key || ':' || batch.publication_scope || ':' || evidence.locator
FROM ingestion.public_contract_observation AS contract
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id
WHERE evidence.id = contract.observation_id;

ALTER TABLE ingestion.public_contract_party ADD COLUMN observation_key text,
    ADD COLUMN identifier_key text GENERATED ALWAYS AS ('decp:organization:' || lower(identifier_type) || ':' || identifier) STORED;

UPDATE ingestion.public_contract_party AS party
SET observation_key = 'decp:party:' || evidence.external_id || ':' || party.locator
FROM ingestion.observation AS evidence
WHERE evidence.id = party.observation_id;

ALTER TABLE ingestion.public_contract_party ALTER COLUMN observation_key SET NOT NULL;

DROP INDEX ingestion.public_contract_party_siren_idx;
DROP INDEX ingestion.public_contract_party_siret_idx;
CREATE INDEX public_contract_party_siren_idx
    ON ingestion.public_contract_party (siren, contract_key, version_key, observation_id) WHERE siren IS NOT NULL;
CREATE INDEX public_contract_party_siret_idx
    ON ingestion.public_contract_party (siret, contract_key, version_key, observation_id) WHERE siret IS NOT NULL;

CREATE OR REPLACE VIEW ingestion.active_public_contract_evidence AS
SELECT contract.observation_id, contract.batch_id, contract.contract_key, contract.version_key, contract.market_id,
       contract.buyer_siret, contract.buyer_identifier_valid, contract.provider, contract.nature, contract.subject,
       contract.cpv, contract.procedure, contract.notification_date, contract.publication_date, contract.amount,
       contract.duration_months, evidence.locator, batch.document_id, batch.publication_scope, batch.revision,
       evidence.external_id AS observation_key
FROM ingestion.public_contract_observation AS contract
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id AND batch.source = 'decp'
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
CROSS JOIN LATERAL (
    SELECT locator, external_id FROM ingestion.public_observation WHERE id = contract.observation_id LIMIT 1
) AS evidence
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          contract.version_key, 'decp:organization:siret:' || contract.buyer_siret
      )
);

CREATE OR REPLACE VIEW read_model.public_contract_evidence AS
SELECT evidence.*
FROM ingestion.active_public_contract_evidence AS evidence
WHERE NOT evidence.buyer_identifier_valid OR NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = left(evidence.buyer_siret, 9) AND legal.outcome IN ('restricted', 'outside-scope')
);

CREATE VIEW ingestion.active_public_contract_party AS
SELECT party.*
FROM ingestion.public_contract_party AS party
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.active_public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
) AS visible
WHERE (party.modification_key IS NULL OR EXISTS (
    SELECT FROM ingestion.active_public_contract_modification
    WHERE observation_id = party.observation_id AND modification_key = party.modification_key
)) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (party.observation_key, party.identifier_key)
);

CREATE OR REPLACE VIEW read_model.public_contract_party AS
SELECT party.*
FROM ingestion.active_public_contract_party AS party
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
) AS visible
WHERE NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = party.siren AND legal.outcome IN ('restricted', 'outside-scope')
);
