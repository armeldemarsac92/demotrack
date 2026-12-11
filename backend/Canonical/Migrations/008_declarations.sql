ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check;
ALTER TABLE ingestion.observation ADD CHECK (
    kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration'));

ALTER TABLE ingestion.position_observation
    ALTER COLUMN organization_key DROP NOT NULL,
    ADD COLUMN effective_from_precision text CHECK (effective_from_precision IN ('day', 'month', 'year')),
    ADD COLUMN effective_to_precision text CHECK (effective_to_precision IN ('day', 'month', 'year')),
    ADD COLUMN effective_from_raw text,
    ADD COLUMN effective_to_raw text,
    ADD COLUMN temporal_conflict boolean NOT NULL DEFAULT false,
    ADD COLUMN declared_retained boolean;
ALTER TABLE knowledge.position ALTER COLUMN organization_id DROP NOT NULL;
ALTER TABLE read_model.projected_position ALTER COLUMN organization_id DROP NOT NULL;

CREATE TABLE ingestion.observation_withdrawal_key (
    observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    scope text NOT NULL CHECK (scope IN ('document', 'observation')),
    external_id text NOT NULL CHECK (external_id <> ''),
    PRIMARY KEY (observation_id, scope, external_id)
);

CREATE TABLE ingestion.declaration_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('declaration') STORED,
    batch_id uuid NOT NULL,
    person_key text NOT NULL,
    provider_id text NOT NULL CHECK (provider_id <> ''),
    provider_version text NOT NULL CHECK (provider_version <> ''),
    declaration_kind text NOT NULL CHECK (declaration_kind <> ''),
    filed_value text,
    filed_precision text CHECK (filed_precision IN ('day', 'month', 'year')),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    FOREIGN KEY (batch_id, person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id),
    UNIQUE (batch_id, provider_id, provider_version)
);

CREATE TABLE knowledge.declaration (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.declaration_observation (observation_id),
    person_id uuid NOT NULL REFERENCES knowledge.identity (id)
);

CREATE INDEX declaration_person_idx ON knowledge.declaration (person_id, observation_id);

CREATE OR REPLACE VIEW ingestion.public_observation AS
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
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (observation.external_id, observation.source_record_id)
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = observation.id
  );

CREATE OR REPLACE VIEW read_model.identity AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
);

CREATE OR REPLACE VIEW read_model.position AS
SELECT projected.observation_id, projected.person_id, projected.organization_id,
       detail.title, detail.normalized_title, detail.position_kind, detail.temporal_status,
       observation.observed_on, detail.effective_from, detail.effective_to,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references,
       coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END)
           AS effective_from_precision,
       coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END)
           AS effective_to_precision,
       detail.temporal_conflict, detail.declared_retained
FROM read_model.projected_position AS projected
JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS person ON person.entity_id = projected.person_id
LEFT JOIN read_model.identity AS organization ON organization.entity_id = projected.organization_id
WHERE (projected.organization_id IS NULL OR organization.entity_id IS NOT NULL)
  AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
  ) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
  ) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
  );

CREATE VIEW read_model.declaration AS
SELECT declaration.observation_id, declaration.person_id, detail.provider_id, detail.provider_version,
       detail.declaration_kind, detail.filed_value, detail.filed_precision,
       batch.source, batch.revision, batch.document_id, observation.external_id, observation.locator
FROM knowledge.declaration AS declaration
JOIN ingestion.declaration_observation AS detail ON detail.observation_id = declaration.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
JOIN knowledge.source_projection AS projection ON projection.source = batch.source AND projection.revision = batch.revision
JOIN ingestion.public_observation AS observation ON observation.id = declaration.observation_id
JOIN read_model.identity AS person ON person.entity_id = declaration.person_id;
