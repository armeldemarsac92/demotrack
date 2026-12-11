ALTER TABLE ingestion.observation_withdrawal_key
    ADD COLUMN carry_forward boolean NOT NULL DEFAULT false;

CREATE TABLE ingestion.observation_exclusion_group (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation (id),
    group_key text NOT NULL CHECK (group_key <> '')
);

CREATE TABLE ingestion.withdrawal_group (
    source text NOT NULL REFERENCES ingestion.source (key),
    group_key text NOT NULL CHECK (group_key <> ''),
    retained_keys text[] NOT NULL,
    PRIMARY KEY (source, group_key)
);

-- Preserve withdrawals made against an earlier mapping of the same declaration export.
UPDATE ingestion.observation_withdrawal_key AS alias SET carry_forward = true
FROM ingestion.observation AS observation
JOIN ingestion.batch AS batch ON batch.id = observation.batch_id
WHERE alias.observation_id = observation.id AND batch.source = 'hatvp'
  AND observation.kind IN ('declaration', 'person') AND alias.scope = 'document'
  AND alias.external_id LIKE 'hatvp:parliament-tuple:%';

INSERT INTO ingestion.withdrawal (source, scope, external_id)
SELECT withdrawal.source, alias.scope, alias.external_id
FROM ingestion.withdrawal AS withdrawal
JOIN ingestion.batch AS batch ON batch.source = withdrawal.source
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
    AND observation.external_id = withdrawal.external_id
JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id AND alias.carry_forward
WHERE withdrawal.source = 'hatvp' AND withdrawal.scope = 'observation'
ON CONFLICT DO NOTHING;

-- The adapter hashes the compact JSON array [provider ID, version] for a mandate's group.
INSERT INTO ingestion.observation_exclusion_group (observation_id, group_key)
SELECT position.observation_id, 'hatvp:mandate:' || encode(sha256(convert_to(
    '["' || declaration.provider_id || '","' || declaration.provider_version || '"]', 'UTF8')), 'hex')
FROM ingestion.position_observation AS position
JOIN ingestion.batch AS batch ON batch.id = position.batch_id
JOIN ingestion.declaration_observation AS declaration ON declaration.batch_id = position.batch_id
    AND declaration.person_key = position.person_key
WHERE batch.source = 'hatvp' AND position.position_kind = 'elected_mandate'
  AND declaration.provider_version ~ '^[A-Za-z0-9._-]+$';

WITH first_target AS (
    SELECT DISTINCT ON (exclusion.group_key) exclusion.group_key, observation.batch_id
    FROM ingestion.withdrawal AS withdrawal
    JOIN ingestion.batch AS batch ON batch.source = withdrawal.source AND batch.accepted_at <= withdrawal.recorded_at
    JOIN ingestion.observation AS observation ON observation.batch_id = batch.id
        AND observation.external_id = withdrawal.external_id
    JOIN ingestion.observation_exclusion_group AS exclusion ON exclusion.observation_id = observation.id
    WHERE withdrawal.source = 'hatvp' AND withdrawal.scope = 'observation' AND observation.visibility = 'public'
    ORDER BY exclusion.group_key, withdrawal.recorded_at, withdrawal.external_id, batch.revision DESC
)
INSERT INTO ingestion.withdrawal_group (source, group_key, retained_keys)
SELECT 'hatvp', target.group_key, ARRAY(
    SELECT sibling.external_id
    FROM ingestion.public_observation AS sibling
    JOIN ingestion.observation_exclusion_group AS exclusion ON exclusion.observation_id = sibling.id
    WHERE sibling.batch_id = target.batch_id AND exclusion.group_key = target.group_key
)
FROM first_target AS target;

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
  )
  AND NOT EXISTS (
    SELECT FROM ingestion.observation_exclusion_group AS exclusion
    JOIN ingestion.withdrawal_group AS withdrawn ON withdrawn.source = batch.source
        AND withdrawn.group_key = exclusion.group_key
    WHERE exclusion.observation_id = observation.id
      AND NOT (observation.external_id = ANY (withdrawn.retained_keys))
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
) AND (
    projected.source <> 'hatvp' OR projected.kind <> 'organization' OR EXISTS (
        SELECT FROM read_model.projected_position AS role
        JOIN ingestion.public_observation AS evidence ON evidence.id = role.observation_id
        WHERE role.organization_id = projected.entity_id AND role.source = projected.source
          AND role.document_id = projected.document_id AND role.source_record_id = projected.source_record_id
    )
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
JOIN ingestion.public_observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS person ON person.entity_id = projected.person_id
LEFT JOIN read_model.identity AS organization ON organization.entity_id = projected.organization_id
WHERE projected.organization_id IS NULL OR organization.entity_id IS NOT NULL;
