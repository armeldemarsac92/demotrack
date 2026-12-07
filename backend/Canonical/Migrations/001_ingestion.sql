CREATE SCHEMA ingestion;

CREATE TABLE ingestion.source (
    key text PRIMARY KEY CHECK (key <> ''),
    revision bigint NOT NULL DEFAULT 0 CHECK (revision >= 0)
);

CREATE TABLE ingestion.document (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    source text NOT NULL REFERENCES ingestion.source (key),
    external_id text NOT NULL,
    version text NOT NULL,
    producer text NOT NULL,
    title text NOT NULL,
    url text NOT NULL,
    license text NOT NULL,
    collected_at timestamptz NOT NULL,
    published_on date,
    provider_updated_at timestamptz,
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    UNIQUE (source, external_id, version, sha256),
    UNIQUE (source, id)
);

CREATE TABLE ingestion.batch (
    id uuid PRIMARY KEY,
    source text NOT NULL REFERENCES ingestion.source (key),
    revision bigint NOT NULL CHECK (revision > 0),
    document_id bigint NOT NULL,
    contract_version integer NOT NULL CHECK (contract_version > 0),
    accepted_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    received integer NOT NULL CHECK (received >= 0),
    rejected integer NOT NULL CHECK (rejected BETWEEN 0 AND received),
    UNIQUE (source, revision),
    UNIQUE (document_id, contract_version),
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document (source, id)
);

CREATE TABLE ingestion.withdrawal (
    source text NOT NULL REFERENCES ingestion.source (key),
    scope text NOT NULL CHECK (scope IN ('document', 'observation')),
    external_id text NOT NULL CHECK (external_id <> ''),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (source, scope, external_id)
);

CREATE TABLE ingestion.batch_coverage (
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    kind text NOT NULL,
    observed integer NOT NULL CHECK (observed >= 0),
    PRIMARY KEY (batch_id, kind)
);

CREATE TABLE ingestion.observation (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    external_id text NOT NULL CHECK (external_id <> ''),
    source_record_id text NOT NULL CHECK (source_record_id <> ''),
    kind text NOT NULL CHECK (kind IN ('person', 'organization', 'position', 'relationship')),
    locator text NOT NULL CHECK (locator <> ''),
    assertion_kind text NOT NULL CHECK (assertion_kind IN ('official_record', 'official_decision', 'declaration', 'assertion')),
    visibility text NOT NULL CHECK (visibility IN ('public', 'restricted')),
    observed_on date,
    document_references text[] NOT NULL,
    UNIQUE (batch_id, external_id),
    UNIQUE (id, kind),
    UNIQUE (id, batch_id)
);

CREATE TABLE ingestion.person_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('person') STORED,
    batch_id uuid NOT NULL,
    source_entity_id text NOT NULL,
    given_name text NOT NULL,
    family_name text NOT NULL,
    normalized_name text NOT NULL,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE,
    UNIQUE (batch_id, source_entity_id)
);

CREATE TABLE ingestion.organization_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('organization') STORED,
    batch_id uuid NOT NULL,
    source_entity_id text NOT NULL,
    display_name text NOT NULL,
    normalized_name text NOT NULL,
    organization_kind text NOT NULL,
    sector text NOT NULL,
    original_type text,
    former_names text[] NOT NULL,
    registry_identifiers text[] NOT NULL,
    invalid_siret boolean,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE,
    UNIQUE (batch_id, source_entity_id)
);

CREATE TABLE ingestion.position_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('position') STORED,
    batch_id uuid NOT NULL,
    person_key text NOT NULL,
    organization_key text NOT NULL,
    title text NOT NULL,
    normalized_title text NOT NULL,
    position_kind text NOT NULL,
    temporal_status text NOT NULL CHECK (temporal_status IN ('observed_current', 'ended', 'planned', 'unknown')),
    effective_from date,
    effective_to date,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE,
    FOREIGN KEY (batch_id, person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id),
    FOREIGN KEY (batch_id, organization_key) REFERENCES ingestion.organization_observation (batch_id, source_entity_id)
);

CREATE TABLE ingestion.relationship_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('relationship') STORED,
    batch_id uuid NOT NULL,
    subject_key text NOT NULL,
    object_key text NOT NULL,
    relationship_type text NOT NULL CHECK (relationship_type IN ('PART_OF', 'DIRECTORY_GROUPING')),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE,
    FOREIGN KEY (batch_id, subject_key) REFERENCES ingestion.organization_observation (batch_id, source_entity_id),
    FOREIGN KEY (batch_id, object_key) REFERENCES ingestion.organization_observation (batch_id, source_entity_id),
    CHECK (subject_key <> object_key)
);

CREATE VIEW ingestion.public_observation AS
SELECT observation.*
FROM ingestion.observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE observation.visibility = 'public'
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = document.external_id
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (observation.external_id, observation.source_record_id)
  );
