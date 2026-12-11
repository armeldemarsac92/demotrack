INSERT INTO ingestion.source (key) VALUES ('decp'), ('entreprises')
ON CONFLICT DO NOTHING;

ALTER TABLE ingestion.batch ADD COLUMN publication_scope text NOT NULL DEFAULT '',
    ADD UNIQUE (source, publication_scope, revision);

CREATE TABLE ingestion.source_scope (
    source text NOT NULL,
    scope text NOT NULL CHECK (scope <> ''),
    revision bigint NOT NULL,
    PRIMARY KEY (source, scope),
    FOREIGN KEY (source, scope, revision) REFERENCES ingestion.batch (source, publication_scope, revision)
);

CREATE TABLE knowledge.scope_projection (
    source text NOT NULL,
    scope text NOT NULL,
    revision bigint NOT NULL,
    PRIMARY KEY (source, scope),
    FOREIGN KEY (source, scope) REFERENCES ingestion.source_scope (source, scope),
    FOREIGN KEY (source, scope, revision) REFERENCES ingestion.batch (source, publication_scope, revision)
);

ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration',
                        'ballot', 'public_contract'));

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
    ON ingestion.public_contract_party (siren, contract_key, observation_id) WHERE siren IS NOT NULL;
CREATE INDEX public_contract_party_siret_idx
    ON ingestion.public_contract_party (siret, contract_key, observation_id) WHERE siret IS NOT NULL;

CREATE VIEW ingestion.active_public_contract_evidence AS
SELECT contract.observation_id, contract.batch_id, contract.contract_key, contract.version_key, contract.market_id,
       contract.buyer_siret, contract.buyer_identifier_valid, contract.provider, contract.nature, contract.subject,
       contract.cpv, contract.procedure, contract.notification_date, contract.publication_date, contract.amount,
       contract.duration_months, evidence.locator, batch.document_id, batch.publication_scope, batch.revision
FROM ingestion.public_contract_observation AS contract
JOIN ingestion.batch AS batch ON batch.id = contract.batch_id AND batch.source = 'decp'
JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision)
    = (batch.source, batch.publication_scope, batch.revision)
JOIN knowledge.scope_projection AS published ON (published.source, published.scope, published.revision)
    = (accepted.source, accepted.scope, accepted.revision)
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation WHERE id = contract.observation_id LIMIT 1
) AS evidence
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id = contract.version_key
);

CREATE VIEW read_model.public_contract_evidence AS SELECT * FROM ingestion.active_public_contract_evidence;

CREATE VIEW ingestion.active_public_contract_modification AS
SELECT modification.*
FROM ingestion.public_contract_modification AS modification
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.active_public_contract_evidence WHERE observation_id = modification.observation_id LIMIT 1
) AS visible
JOIN ingestion.public_contract_observation AS contract ON contract.observation_id = modification.observation_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
      AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
          modification.modification_key, contract.contract_key || ':modification:' || modification.number
      )
);

CREATE VIEW read_model.public_contract_modification AS SELECT * FROM ingestion.active_public_contract_modification;

CREATE VIEW read_model.public_contract_party AS
SELECT party.*
FROM ingestion.public_contract_party AS party
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
) AS visible
WHERE party.modification_key IS NULL OR EXISTS (
    SELECT FROM read_model.public_contract_modification
    WHERE observation_id = party.observation_id AND modification_key = party.modification_key
);
