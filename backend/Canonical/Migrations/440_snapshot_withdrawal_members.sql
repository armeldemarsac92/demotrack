-- The restored schema already stores the employer reference and exclusion groups.
DO $schema$
BEGIN
    IF to_regclass('ingestion.observation_exclusion_group') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.position_observation
        ADD COLUMN employer_person_key text,
        ADD COLUMN employer_position_key text,
        ADD FOREIGN KEY (batch_id, employer_person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id),
        ADD FOREIGN KEY (batch_id, employer_position_key) REFERENCES ingestion.observation (batch_id, external_id),
        ADD CHECK (employer_position_key IS NULL OR employer_person_key IS NOT NULL);
    ALTER TABLE ingestion.observation_withdrawal_key ADD COLUMN carry_forward boolean NOT NULL DEFAULT false;
    CREATE TABLE ingestion.observation_exclusion_group (
        observation_id bigint PRIMARY KEY REFERENCES ingestion.observation (id),
        group_key text NOT NULL CHECK (group_key <> ''),
        member_key text NOT NULL CHECK (member_key <> '')
    );
    CREATE TABLE ingestion.withdrawal_group (
        source text NOT NULL REFERENCES ingestion.source (key),
        group_key text NOT NULL CHECK (group_key <> ''),
        retained_keys text[] NOT NULL,
        PRIMARY KEY (source, group_key)
    );

    CREATE OR REPLACE VIEW ingestion.public_observation AS
    SELECT proof.*
    FROM ingestion.observation AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    WHERE proof.visibility = 'public'
      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = batch.document_id)
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_document AS linked
          JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
          WHERE linked.observation_id = proof.id)
      AND NOT EXISTS (
          SELECT FROM ingestion.withdrawal AS withdrawn
          WHERE withdrawn.source = batch.source AND withdrawn.scope = 'observation'
            AND withdrawn.external_id IN (proof.external_id, proof.source_record_id))
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_withdrawal_key AS alias
          JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
              (batch.source, alias.scope, alias.external_id)
          WHERE alias.observation_id = proof.id)
      AND NOT EXISTS (
          SELECT FROM ingestion.observation_exclusion_group AS member
          JOIN ingestion.withdrawal_group AS guard ON (guard.source, guard.group_key) = (batch.source, member.group_key)
          WHERE member.observation_id = proof.id AND NOT member.member_key = ANY(guard.retained_keys));
END
$schema$;

-- Historical source document keys are public identifiers, not edition ordering keys.
CREATE FUNCTION ingestion.edition_keys(producer text, ref text, version text, digest text, url text)
RETURNS text[] LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $keys$
    SELECT ingestion.document_withdrawal_keys(producer, ref, version, digest)
        || ARRAY[nullif(url, ''), legacy, original, original || ':mandates-v3', original || ':mandates-v4']
    FROM (SELECT ingestion.legacy_public_document_key(producer, ref, version, digest) AS legacy) AS supplied
    CROSS JOIN LATERAL (SELECT substring(legacy FROM '^(.+):mandates-v5$') AS original) AS historical;
$keys$;

CREATE OR REPLACE VIEW ingestion.withdrawn_document AS
SELECT d.id, d.source, w.external_id AS withdrawal_key
FROM ingestion.document AS d
JOIN ingestion.withdrawal AS w ON w.source = d.source AND w.scope = 'document'
  AND w.external_id = ANY(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url));

-- Older editions identified occurrences by their own keys and legacy locators.
-- Parent keys can invalidate an occurrence but do not identify a withdrawn member.
ALTER TABLE ingestion.observation_exclusion_group ADD COLUMN member_aliases text[];
UPDATE ingestion.observation_exclusion_group AS m
SET member_aliases = ARRAY(
    SELECT w.external_id FROM ingestion.observation_withdrawal_key AS w
    WHERE w.observation_id = m.observation_id AND w.scope = 'observation'
      AND starts_with(w.external_id, 'assemblee:collaboration')
)
WHERE starts_with(m.group_key, 'assemblee:collaborations:');

-- A withdrawal freezes the known siblings for that edition. A later edition
-- cannot lift the exclusion by changing a name, locator or order of rows.
CREATE FUNCTION ingestion.restrict_members(source_key text, requested text, incoming jsonb)
RETURNS void LANGUAGE sql AS $restrict$
    WITH members AS MATERIALIZED (
        SELECT b.revision, g.group_key, g.member_key, o.external_id, o.source_record_id, g.member_aliases
        FROM ingestion.observation_exclusion_group AS g
        JOIN ingestion.observation AS o ON o.id = g.observation_id
        JOIN ingestion.batch AS b ON b.id = o.batch_id
        WHERE requested IS NOT NULL AND b.source = source_key AND g.member_aliases IS NOT NULL
        UNION ALL
        SELECT 0, * FROM jsonb_to_recordset(incoming) AS m(
            group_key text, member_key text, external_id text, source_record_id text, member_aliases text[])
        WHERE m.group_key IS NOT NULL
    ), targets AS MATERIALIZED (
        SELECT DISTINCT m.revision, m.group_key, m.member_key
        FROM members AS m
        JOIN ingestion.withdrawal AS w ON w.source = source_key AND w.scope = 'observation'
          AND (requested IS NULL OR w.external_id = requested)
          AND w.external_id = ANY(ARRAY[m.external_id, m.source_record_id, m.member_key] || m.member_aliases)
        -- A second occurrence can narrow the surviving siblings, even when
        -- the member itself is already withdrawn. Replays cannot do so.
        WHERE (requested IS NOT NULL AND requested <> m.member_key) OR NOT EXISTS (
            SELECT FROM ingestion.withdrawal_group AS guard
            JOIN ingestion.withdrawal AS prior ON prior.source = guard.source
                AND prior.scope = 'observation' AND prior.external_id = m.member_key
            WHERE (guard.source, guard.group_key) = (source_key, m.group_key)
        )
        ORDER BY m.revision, m.group_key, m.member_key
        LIMIT CASE WHEN requested IS NOT NULL THEN 1 END
    ), stable AS (
        INSERT INTO ingestion.withdrawal (source, scope, external_id)
        SELECT DISTINCT source_key, 'observation', member_key FROM targets ON CONFLICT DO NOTHING
    )
    INSERT INTO ingestion.withdrawal_group (source, group_key, retained_keys)
    SELECT source_key, affected.group_key, ARRAY(
        SELECT DISTINCT m.member_key FROM members AS m
        WHERE (m.group_key, m.revision) = (affected.group_key, affected.revision)
          AND NOT EXISTS (SELECT FROM targets t WHERE t.group_key = m.group_key AND t.member_key = m.member_key)
        ORDER BY m.member_key
    )
    FROM (SELECT DISTINCT group_key, revision FROM targets) AS affected
    ON CONFLICT (source, group_key) DO UPDATE SET retained_keys = ARRAY(
        SELECT unnest(ingestion.withdrawal_group.retained_keys) INTERSECT SELECT unnest(EXCLUDED.retained_keys)
    );
$restrict$;

-- Apply exclusions recorded before the group metadata was available to this writer.
SELECT ingestion.restrict_members(w.source, w.external_id, NULL)
FROM ingestion.withdrawal AS w
WHERE w.scope = 'observation' AND EXISTS (
    SELECT FROM ingestion.observation_exclusion_group AS m
    JOIN ingestion.observation AS o ON o.id = m.observation_id
    JOIN ingestion.batch AS b ON b.id = o.batch_id
    WHERE b.source = w.source AND m.member_aliases IS NOT NULL
      AND w.external_id = ANY(ARRAY[o.external_id, o.source_record_id, m.member_key] || m.member_aliases)
);
