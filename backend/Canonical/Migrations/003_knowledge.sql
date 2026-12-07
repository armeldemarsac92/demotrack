CREATE SCHEMA knowledge;
CREATE SCHEMA read_model;

CREATE TABLE knowledge.source_projection (
    source text PRIMARY KEY,
    revision bigint NOT NULL,
    FOREIGN KEY (source, revision) REFERENCES ingestion.batch (source, revision)
);

CREATE TABLE knowledge.identity (
    id uuid PRIMARY KEY,
    source text NOT NULL REFERENCES ingestion.source (key),
    kind text NOT NULL CHECK (kind IN ('person', 'organization')),
    source_entity_id text NOT NULL CHECK (btrim(source_entity_id) <> ''),
    UNIQUE (source, kind, source_entity_id)
);

CREATE TABLE knowledge.identity_evidence (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation (id),
    entity_id uuid NOT NULL REFERENCES knowledge.identity (id)
);

CREATE INDEX identity_evidence_entity_idx ON knowledge.identity_evidence (entity_id);

CREATE TABLE knowledge.position (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation (observation_id),
    person_id uuid NOT NULL REFERENCES knowledge.identity (id),
    organization_id uuid NOT NULL REFERENCES knowledge.identity (id)
);

CREATE TABLE knowledge.relationship (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.relationship_observation (observation_id),
    subject_id uuid NOT NULL REFERENCES knowledge.identity (id),
    object_id uuid NOT NULL REFERENCES knowledge.identity (id)
);

CREATE VIEW knowledge.identity_observation AS
SELECT observation_id, batch_id, 'person'::text AS kind, source_entity_id,
       concat_ws(' ', given_name, family_name) AS display_name, normalized_name
FROM ingestion.person_observation
WHERE btrim(source_entity_id) <> ''
UNION ALL
SELECT observation_id, batch_id, 'organization'::text AS kind, source_entity_id,
       display_name, normalized_name
FROM ingestion.organization_observation
WHERE btrim(source_entity_id) <> '';

CREATE TABLE read_model.projected_identity (
    entity_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    kind text NOT NULL,
    display_name text NOT NULL,
    normalized_name text NOT NULL,
    observation_id bigint NOT NULL UNIQUE REFERENCES ingestion.observation (id),
    source_record_id text NOT NULL,
    external_id text NOT NULL,
    source text NOT NULL,
    source_entity_id text NOT NULL,
    revision bigint NOT NULL,
    document_id bigint NOT NULL REFERENCES ingestion.document (id),
    document_key text NOT NULL
);

CREATE INDEX projected_identity_source_idx ON read_model.projected_identity (source);
CREATE INDEX projected_identity_kind_idx ON read_model.projected_identity (kind, entity_id);
CREATE INDEX projected_identity_name_idx ON read_model.projected_identity (normalized_name text_pattern_ops);

CREATE TABLE read_model.projected_position (
    observation_id bigint PRIMARY KEY REFERENCES knowledge.position (observation_id),
    person_id uuid NOT NULL REFERENCES knowledge.identity (id),
    organization_id uuid NOT NULL REFERENCES knowledge.identity (id),
    source text NOT NULL,
    revision bigint NOT NULL,
    document_id bigint NOT NULL REFERENCES ingestion.document (id),
    document_key text NOT NULL,
    source_record_id text NOT NULL,
    external_id text NOT NULL
);

CREATE INDEX projected_position_source_idx ON read_model.projected_position (source);
CREATE INDEX projected_position_person_idx ON read_model.projected_position (person_id, observation_id);
CREATE INDEX projected_position_organization_idx ON read_model.projected_position (organization_id, observation_id);

CREATE TABLE read_model.projected_relationship (
    observation_id bigint PRIMARY KEY REFERENCES knowledge.relationship (observation_id),
    subject_id uuid NOT NULL REFERENCES knowledge.identity (id),
    object_id uuid NOT NULL REFERENCES knowledge.identity (id),
    source text NOT NULL,
    revision bigint NOT NULL,
    document_id bigint NOT NULL REFERENCES ingestion.document (id),
    document_key text NOT NULL,
    source_record_id text NOT NULL,
    external_id text NOT NULL
);

CREATE INDEX projected_relationship_source_idx ON read_model.projected_relationship (source);
CREATE INDEX projected_relationship_subject_idx ON read_model.projected_relationship (subject_id, observation_id);
CREATE INDEX projected_relationship_object_idx ON read_model.projected_relationship (object_id, observation_id);

CREATE VIEW read_model.identity AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
);

CREATE VIEW read_model.position AS
SELECT projected.observation_id, projected.person_id, projected.organization_id,
       detail.title, detail.normalized_title, detail.position_kind, detail.temporal_status,
       observation.observed_on, detail.effective_from, detail.effective_to,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references
FROM read_model.projected_position AS projected
JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS person ON person.entity_id = projected.person_id
JOIN read_model.identity AS organization ON organization.entity_id = projected.organization_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
);

CREATE VIEW read_model.relationship AS
SELECT projected.observation_id, projected.subject_id, projected.object_id,
       detail.relationship_type, observation.observed_on,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references
FROM read_model.projected_relationship AS projected
JOIN ingestion.relationship_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS subject ON subject.entity_id = projected.subject_id
JOIN read_model.identity AS object ON object.entity_id = projected.object_id
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
);
