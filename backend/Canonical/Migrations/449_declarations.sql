-- Match the filing contract already present in the historical database.
DO $schema$
BEGIN
    IF to_regclass('ingestion.declaration_observation') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check CHECK (kind IN
            ('person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment', 'declaration'));
    ALTER TABLE ingestion.position_observation
        ADD COLUMN effective_from_raw text, ADD COLUMN effective_to_raw text,
        ADD COLUMN municipality_code text, ADD COLUMN municipality_code_locator text,
        DROP CONSTRAINT position_observation_effective_from_precision_check,
        DROP CONSTRAINT position_observation_effective_to_precision_check,
        ADD CHECK (effective_from_precision IN ('year', 'month', 'day', 'second')),
        ADD CHECK (effective_to_precision IN ('year', 'month', 'day', 'second'));
    CREATE OR REPLACE VIEW read_model.graph_position_time AS
        SELECT observation_id, temporal_conflict, effective_from_raw, effective_to_raw
        FROM ingestion.position_observation;

    CREATE TABLE ingestion.declaration_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('declaration') STORED,
        batch_id uuid NOT NULL,
        person_key text NOT NULL,
        provider_id text NOT NULL CHECK (provider_id <> ''),
        provider_version text NOT NULL CHECK (provider_version <> ''),
        declaration_kind text NOT NULL CHECK (declaration_kind <> ''),
        filed_value text,
        filed_precision text CHECK (filed_precision IN ('second', 'day', 'month', 'year')),
        UNIQUE (batch_id, provider_id, provider_version),
        UNIQUE (observation_id, batch_id, person_key),
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
        FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
        FOREIGN KEY (batch_id, person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id)
    );
    CREATE TABLE knowledge.declaration (
        observation_id bigint PRIMARY KEY REFERENCES ingestion.declaration_observation (observation_id),
        person_id uuid NOT NULL REFERENCES knowledge.identity (id)
    );
    CREATE INDEX declaration_person_idx ON knowledge.declaration (person_id, observation_id);

    -- Materialize the non-null withdrawn document ids once. Per-row edition key
    -- lookups repeated the same digest and URL checks for every role in a filing.
    CREATE OR REPLACE VIEW ingestion.public_observation AS
    SELECT proof.*
    FROM ingestion.observation AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    WHERE proof.visibility = 'public'
      AND batch.document_id NOT IN (SELECT id FROM ingestion.withdrawn_document)
      AND proof.id NOT IN (
          SELECT linked.observation_id FROM ingestion.observation_document AS linked
          JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id)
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

    -- The organisation is only identified by its mention in this filing.
    CREATE OR REPLACE VIEW read_model.identity AS
    SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id,
           entry.source, entry.source_entity_id, entry.revision, entry.document_id
    FROM read_model.projected_identity AS entry
    CROSS JOIN LATERAL (
        SELECT FROM ingestion.public_observation WHERE id = entry.observation_id LIMIT 1
    ) AS visible
    LEFT JOIN ingestion.organization_observation AS org ON org.observation_id = entry.observation_id
    WHERE NOT EXISTS (
          SELECT FROM knowledge.superseded_edition AS old
          WHERE (old.source, old.revision) = (entry.source, entry.revision))
      AND (org.organization_kind IS NULL OR org.organization_kind NOT IN ('declared_organization', 'declared_municipality')
           OR EXISTS (
               SELECT FROM read_model.projected_position AS role
               CROSS JOIN LATERAL (
                   SELECT FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
               ) AS active
               WHERE role.organization_id = entry.entity_id AND role.source = entry.source
                 AND role.document_id = entry.document_id AND role.source_record_id = entry.source_record_id));

    CREATE OR REPLACE FUNCTION read_model.directory_source_proof_is_public(entry read_model.projected_identity)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $entry$
        SELECT entry.kind <> 'organization' OR EXISTS (
            SELECT FROM read_model.identity WHERE entity_id = entry.entity_id)
    $entry$;

    CREATE VIEW read_model.declaration AS
    SELECT link.observation_id, link.person_id, filing.provider_id, filing.provider_version,
           filing.declaration_kind, filing.filed_value, filing.filed_precision,
           batch.source, batch.revision, batch.document_id, proof.external_id, proof.locator
    FROM knowledge.declaration AS link
    JOIN ingestion.declaration_observation AS filing USING (observation_id)
    JOIN ingestion.batch AS batch ON batch.id = filing.batch_id
    JOIN knowledge.source_projection AS current USING (source, revision)
    CROSS JOIN LATERAL (
        SELECT external_id, locator FROM ingestion.public_observation WHERE id = filing.observation_id LIMIT 1
    ) AS proof
    CROSS JOIN LATERAL (SELECT FROM read_model.identity WHERE entity_id = link.person_id LIMIT 1) AS person;

    CREATE OR REPLACE VIEW read_model.source_excerpt AS
    SELECT observation_id, 'declaration'::text AS kind, NULL::date AS published_on,
           NULL::text AS context_locator, NULL::text AS excerpt, filed_value AS filed_at
    FROM read_model.declaration;

    CREATE OR REPLACE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$
        SELECT CASE kind
            WHEN 'ballot' THEN EXISTS (SELECT FROM read_model.parliament_ballot WHERE observation_id = proof_id)
            WHEN 'declaration' THEN EXISTS (SELECT FROM read_model.declaration WHERE observation_id = proof_id)
            ELSE false END
    $proof$;

    CREATE OR REPLACE FUNCTION ingestion.document_withdrawal_keys(
        document_source text, document_key text, document_version text, digest text)
    RETURNS text[] LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT AS $keys$
        SELECT ARRAY[document_key] || CASE document_source
            WHEN 'jorf' THEN ARRAY(SELECT 'jorf:' || digest || ':rules:' || n FROM generate_series(7, 26) AS v(n))
            WHEN 'hatvp' THEN ARRAY['hatvp:' || digest || ':v2', 'hatvp:' || digest || ':v6',
                                   'hatvp:' || digest || ':v7', 'hatvp:' || digest || ':v9']
            ELSE ARRAY[]::text[] END
    $keys$;
END
$schema$;

CREATE OR REPLACE FUNCTION ingestion.restrict_members(source_key text, requested text, incoming jsonb)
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
        -- A stable key can appear in several editions. Keep the siblings of the current
        -- publication, even when the withdrawn key is only known from an older one.
        SELECT DISTINCT CASE WHEN requested IS NOT NULL AND m.external_id = m.member_key
            THEN coalesce((SELECT revision FROM knowledge.source_projection WHERE source = source_key), m.revision)
            ELSE m.revision END AS revision, m.group_key, m.member_key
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
        ORDER BY 1, m.group_key, m.member_key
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

-- Historical mandates had an implicit member key. Use the same exclusion mechanism as current snapshots.
UPDATE ingestion.observation_exclusion_group AS m
SET member_key = coalesce(m.member_key, o.external_id), member_aliases = '{}'
FROM ingestion.observation AS o
WHERE m.observation_id = o.id AND starts_with(m.group_key, 'hatvp:mandate:') AND m.member_aliases IS NULL;

INSERT INTO ingestion.withdrawal (source, scope, external_id)
SELECT b.source, k.scope, k.external_id
FROM ingestion.withdrawal w
JOIN ingestion.batch b ON b.source = w.source
JOIN ingestion.observation o ON (o.batch_id, o.external_id) = (b.id, w.external_id)
JOIN ingestion.observation_withdrawal_key k ON k.observation_id = o.id AND k.carry_forward
WHERE w.source = 'hatvp' AND w.scope = 'observation'
ON CONFLICT DO NOTHING;

SELECT ingestion.restrict_members(source, external_id, NULL)
FROM ingestion.withdrawal WHERE source = 'hatvp' AND scope = 'observation';
