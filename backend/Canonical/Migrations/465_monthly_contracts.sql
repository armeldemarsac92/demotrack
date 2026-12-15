INSERT INTO ingestion.source (key) VALUES ('decp') ON CONFLICT DO NOTHING;

-- Restored databases already hold the original publication scopes and their observations.
DO $schema$
BEGIN
    IF to_regclass('ingestion.public_contract_observation') IS NOT NULL THEN
        RETURN;
    END IF;

    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check CHECK (kind IN (
            'person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment',
            'declaration', 'interest', 'lobbying_exercise', 'lobbying_activity', 'lobbying_client', 'public_contract'));

    CREATE TABLE ingestion.public_contract_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('public_contract') STORED,
        batch_id uuid NOT NULL,
        contract_key text NOT NULL CHECK (contract_key ~ '^decp:contract:[0-9]{14}:[0-9a-f]{64}$'),
        version_key text NOT NULL CHECK (version_key ~ '^decp:contract:[0-9]{14}:[0-9a-f]{64}:[0-9a-f]{64}$'),
        market_id text NOT NULL CHECK (market_id <> ''),
        buyer_siret text NOT NULL CHECK (buyer_siret ~ '^[0-9]{14}$'),
        buyer_identifier_valid boolean NOT NULL,
        provider text,
        nature text,
        subject text,
        cpv text,
        procedure text,
        notification_date date,
        publication_date date,
        amount numeric,
        duration_months integer,
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
        FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
        UNIQUE (observation_id, batch_id, contract_key, version_key)
    );
    CREATE INDEX public_contract_key_idx ON ingestion.public_contract_observation (contract_key, version_key, observation_id);
    CREATE INDEX public_contract_batch_idx ON ingestion.public_contract_observation (batch_id, contract_key, version_key, observation_id);

    CREATE TABLE ingestion.public_contract_modification (
        observation_id bigint NOT NULL REFERENCES ingestion.public_contract_observation (observation_id),
        modification_ordinal integer NOT NULL CHECK (modification_ordinal > 0),
        modification_key text NOT NULL,
        number integer NOT NULL,
        notification_date date,
        publication_date date,
        amount numeric,
        duration_months integer,
        locator text NOT NULL CHECK (locator <> ''),
        PRIMARY KEY (observation_id, modification_ordinal),
        UNIQUE (observation_id, modification_key)
    );

    CREATE TABLE ingestion.public_contract_party (
        observation_id bigint NOT NULL,
        batch_id uuid NOT NULL,
        contract_key text NOT NULL,
        version_key text NOT NULL,
        party_ordinal integer NOT NULL CHECK (party_ordinal > 0),
        modification_key text,
        role text NOT NULL CHECK (role IN ('buyer', 'holder') AND (role = 'holder' OR modification_key IS NULL)),
        identifier_type text NOT NULL CHECK (identifier_type IN ('SIREN', 'SIRET', 'TVA', 'HORS-UE', 'RIDET')),
        identifier text NOT NULL CHECK (identifier <> ''),
        identifier_valid boolean NOT NULL,
        siren text,
        siret text,
        locator text NOT NULL CHECK (locator <> ''),
        observation_key text NOT NULL,
        identifier_key text GENERATED ALWAYS AS ('decp:organization:' || lower(identifier_type) || ':' || identifier) STORED,
        PRIMARY KEY (observation_id, party_ordinal),
        FOREIGN KEY (observation_id, batch_id, contract_key, version_key)
            REFERENCES ingestion.public_contract_observation (observation_id, batch_id, contract_key, version_key),
        FOREIGN KEY (observation_id, modification_key)
            REFERENCES ingestion.public_contract_modification (observation_id, modification_key),
        CHECK (siren IS NULL OR siren ~ '^[0-9]{9}$'),
        CHECK (siret IS NULL OR (siret ~ '^[0-9]{14}$' AND siren IS NOT NULL AND left(siret, 9) = siren)),
        CHECK (identifier_valid OR (siren IS NULL AND siret IS NULL))
    );
    CREATE INDEX public_contract_party_siren_idx
        ON ingestion.public_contract_party (siren, contract_key, version_key, observation_id) WHERE siren IS NOT NULL;
    CREATE INDEX public_contract_party_siret_idx
        ON ingestion.public_contract_party (siret, contract_key, version_key, observation_id) WHERE siret IS NOT NULL;

    CREATE VIEW read_model.legal_unit_status AS
    SELECT detail.siren, detail.outcome
    FROM ingestion.source_scope accepted
    JOIN ingestion.batch batch ON (batch.source, batch.publication_scope, batch.revision)
        = (accepted.source, accepted.scope, accepted.revision)
    JOIN ingestion.legal_unit_observation detail ON detail.batch_id = batch.id AND detail.siren = accepted.scope
    WHERE accepted.source = 'entreprises';
END
$schema$;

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

CREATE OR REPLACE VIEW ingestion.active_public_contract_modification AS
SELECT modification.*
FROM ingestion.public_contract_modification AS modification
CROSS JOIN LATERAL (
    SELECT contract_key, observation_key FROM ingestion.active_public_contract_evidence
    WHERE observation_id = modification.observation_id LIMIT 1
) AS contract
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          modification.modification_key, contract.contract_key || ':modification:' || modification.number,
          contract.observation_key || ':modification:' || modification.modification_ordinal
      )
);

CREATE OR REPLACE VIEW read_model.public_contract_modification AS
SELECT modification.*
FROM ingestion.active_public_contract_modification AS modification
CROSS JOIN LATERAL (
    SELECT FROM read_model.public_contract_evidence WHERE observation_id = modification.observation_id LIMIT 1
) AS visible;

CREATE OR REPLACE VIEW ingestion.active_public_contract_party AS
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

-- A declared identifier remains citable after its legal link is withdrawn.
-- Never use a withdrawn SIREN or a retired document-specific record for matching.
CREATE OR REPLACE VIEW read_model.public_contract_party AS
SELECT party.observation_id, party.batch_id, party.contract_key, party.version_key,
       party.party_ordinal, party.modification_key, party.role, party.identifier_type, party.identifier,
       party.identifier_valid, CASE WHEN link.allowed THEN party.siren END AS siren,
       CASE WHEN link.allowed THEN party.siret END AS siret, party.locator, party.observation_key, party.identifier_key
FROM ingestion.active_public_contract_party AS party
CROSS JOIN LATERAL (
    SELECT document_id FROM read_model.public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
) AS visible
JOIN ingestion.document AS document ON document.id = visible.document_id
CROSS JOIN LATERAL (
    SELECT NOT EXISTS (
        SELECT FROM ingestion.withdrawal AS retired
        WHERE retired.source = 'decp' AND retired.scope = 'observation'
          AND retired.external_id IN (party.siren, party.identifier_key || ':' ||
              ingestion.legacy_public_document_key(document.source, document.external_id, document.version, document.sha256))
    ) AS allowed OFFSET 0
) AS link
WHERE NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = party.siren AND legal.outcome IN ('restricted', 'outside-scope')
);

DO $schema$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE OR REPLACE FUNCTION read_model.source_document_scoped_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
            SELECT CASE kind
                WHEN 'amendment' THEN EXISTS (SELECT FROM read_model.parliament_amendment WHERE observation_id = proof_id)
                WHEN 'public_contract' THEN EXISTS (SELECT FROM read_model.public_contract_evidence WHERE observation_id = proof_id)
                ELSE false END
        $proof$;
    END IF;
END
$schema$;

-- DECP is scoped by archive month. Rebuilding an accepted and projected
-- month must not grant visibility to other scoped documents.
CREATE OR REPLACE VIEW knowledge.maintained_batch AS
SELECT batch.id, current.source, current.scope, current.revision
FROM knowledge.published_revision AS current
JOIN ingestion.batch AS batch USING (source, revision)
WHERE current.visible OR EXISTS (
    SELECT FROM ingestion.legal_unit_observation AS unit WHERE unit.batch_id = batch.id)
    OR (current.source = 'decp' AND EXISTS (
        SELECT FROM ingestion.source_scope AS accepted
        WHERE (accepted.source, accepted.scope, accepted.revision)
            = (current.source, current.scope, current.revision)));
