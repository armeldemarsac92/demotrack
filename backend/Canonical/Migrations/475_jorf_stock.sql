-- The restored stock already has typed decisions and their projected evidence.
-- Keep it readable while admitting new receipts through the common publisher.
INSERT INTO ingestion.source (key) VALUES ('jorf') ON CONFLICT DO NOTHING;
ALTER TABLE ingestion.batch ADD COLUMN IF NOT EXISTS coverage_start date,
    ADD COLUMN IF NOT EXISTS coverage_end date;

-- Keep both the original archive permalink and its versioned key. An annual
-- withdrawal also applies to the matching days in a larger window of the same archive.
CREATE OR REPLACE FUNCTION ingestion.edition_keys(producer text, ref text, version text, digest text, url text)
RETURNS text[] LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT ingestion.document_withdrawal_keys(producer, ref, version, digest)
        || ARRAY[nullif(url, ''), legacy, original, original || ':mandates-v3', original || ':mandates-v4']
        || CASE WHEN producer = 'jorf' AND split_part(version, ':', 3) = 'stock'
                THEN ARRAY[split_part(legacy, ':rules:', 1),
                           split_part(legacy, ':rules:', 1) || ':rules:' || split_part(version, ':', 2)]
                ELSE ARRAY[]::text[] END
    FROM (SELECT ingestion.legacy_public_document_key(producer, ref, version, digest) AS legacy) AS supplied
    CROSS JOIN LATERAL (SELECT substring(legacy FROM '^(.+):mandates-v5$') AS original) AS historical;
$$;

CREATE FUNCTION ingestion.jorf_withdrawal_years(key text, stock_version text, digest text)
RETURNS TABLE(first_year integer, last_year integer) LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT ROWS 1 AS $$
    SELECT parts[2]::integer, coalesce(parts[3], parts[2])::integer
    FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?(?::rules:[0-9]+)?$') AS match(parts)
    WHERE split_part(stock_version, ':', 3) = 'stock' AND parts[1] = digest;
$$;

CREATE OR REPLACE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.jorf_withdrawal_years(key, stock_version, digest)
        WHERE extract(year FROM published_on) BETWEEN first_year AND last_year
    );
$$;

CREATE FUNCTION ingestion.link_jorf_withdrawals(import_id uuid, removed_key text) RETURNS void LANGUAGE sql AS $$
    WITH affected AS MATERIALIZED (
        SELECT b.id, w.external_id, years.*
        FROM ingestion.withdrawal w
        JOIN ingestion.document d ON d.source = w.source AND starts_with(w.external_id, 'jorf:' || d.sha256 || ':year:')
        JOIN ingestion.batch b ON b.document_id = d.id AND b.source = w.source
        CROSS JOIN LATERAL ingestion.jorf_withdrawal_years(w.external_id, d.version, d.sha256) years
        WHERE w.source = 'jorf' AND w.scope = 'document' AND b.native_publication
          AND (import_id IS NULL OR b.id = import_id) AND (removed_key IS NULL OR w.external_id = removed_key)
    )
    INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id, carry_forward)
    SELECT o.id, 'document', a.external_id, false
    FROM affected a JOIN ingestion.observation o ON o.batch_id = a.id
    WHERE extract(year FROM o.observed_on) BETWEEN a.first_year AND a.last_year
    ON CONFLICT DO NOTHING;
$$;

CREATE OR REPLACE FUNCTION knowledge.recheck_withdrawal(removed ingestion.withdrawal, include_direct boolean)
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    affected record;
BEGIN
    FOR affected IN
        WITH current AS MATERIALIZED (
            -- A year can cover many positions in overlapping windows. Recheck
            -- the affected archive once, with each proof still filtered individually.
            SELECT live.id, CASE WHEN live.source = 'jorf' AND removed.scope = 'document'
                                       AND starts_with(live.scope, 'stock:') THEN d.external_id END AS archive
            FROM knowledge.maintained_batch live
            JOIN ingestion.batch b ON b.id = live.id
            JOIN ingestion.document d ON d.id = b.document_id
            WHERE live.source = removed.source
        ), keys AS (
            SELECT current.id, removed.scope AS scope, removed.external_id AS key FROM current
            WHERE include_direct AND removed.scope = 'observation'
            UNION
            SELECT current.id, 'document', document.external_id
            FROM current JOIN ingestion.batch AS batch ON batch.id = current.id
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE removed.scope = 'document' AND (include_direct OR document.external_id <> removed.external_id)
              AND removed.external_id = ANY(ingestion.edition_keys(
                document.source, document.external_id, document.version, document.sha256, document.url))
            UNION
            SELECT current.id, CASE WHEN current.archive IS NULL THEN 'observation' ELSE 'document' END,
                   coalesce(current.archive, proof.external_id)
            FROM (
                SELECT observation_id FROM ingestion.observation_withdrawal_key
                WHERE (scope, external_id) = (removed.scope, removed.external_id)
                UNION ALL
                SELECT linked.observation_id FROM ingestion.document AS document
                JOIN ingestion.observation_document AS linked ON linked.document_id = document.id
                WHERE removed.scope = 'document' AND document.source = removed.source
                  AND removed.external_id = ANY(ingestion.edition_keys(
                      document.source, document.external_id, document.version, document.sha256, document.url))
            ) AS alias
            JOIN ingestion.observation AS proof ON proof.id = alias.observation_id
            JOIN current ON current.id = proof.batch_id
        )
        SELECT array_agg(id) AS batches, scope, key FROM keys GROUP BY scope, key
    LOOP
        PERFORM knowledge.refresh_legal_units(affected.batches, NULL, affected.scope, affected.key);
        PERFORM knowledge.reconcile_mandates(affected.batches, affected.scope, affected.key);
    END LOOP;
END;
$$;

DO $schema$
BEGIN
    IF to_regclass('ingestion.nominal_decision_observation') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
        ADD CONSTRAINT observation_kind_check CHECK (kind IN (
            'person', 'organization', 'position', 'relationship', 'ethics_opinion', 'ballot', 'amendment',
            'declaration', 'interest', 'lobbying_exercise', 'lobbying_activity', 'lobbying_client', 'public_contract',
            'registry_unit', 'registry_mandate', 'nominal_decision'));
    CREATE TABLE ingestion.nominal_decision_observation (
        observation_id bigint PRIMARY KEY,
        kind text GENERATED ALWAYS AS ('nominal_decision') STORED,
        batch_id uuid NOT NULL,
        person_key text NOT NULL,
        decision_kind text NOT NULL,
        text_id text NOT NULL,
        article_id text NOT NULL,
        title text NOT NULL,
        excerpt text NOT NULL CHECK (excerpt <> ''),
        published_on date NOT NULL,
        signed_on date,
        effective_on date,
        context_locator text,
        context_excerpt text,
        cabinet_issuer jsonb,
        extracted_role_title text,
        FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
        FOREIGN KEY (batch_id, person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id)
    );
    CREATE INDEX nominal_decision_by_batch ON ingestion.nominal_decision_observation(batch_id, person_key);
    CREATE TABLE knowledge.nominal_decision (
        observation_id bigint PRIMARY KEY REFERENCES ingestion.nominal_decision_observation,
        subject_id uuid NOT NULL REFERENCES knowledge.identity
    );
    CREATE TABLE read_model.projected_nominal_decision (
        observation_id bigint PRIMARY KEY REFERENCES knowledge.nominal_decision,
        subject_id uuid NOT NULL REFERENCES knowledge.identity,
        normalized_name text NOT NULL,
        text_id text NOT NULL,
        article_id text NOT NULL,
        document_id bigint NOT NULL REFERENCES ingestion.document,
        document_key text NOT NULL,
        source_record_id text NOT NULL,
        external_id text NOT NULL,
        source text NOT NULL,
        revision bigint NOT NULL
    );
    CREATE INDEX decision_by_subject ON read_model.projected_nominal_decision(subject_id, observation_id);
    CREATE INDEX decision_by_document ON read_model.projected_nominal_decision(document_id, observation_id);

    CREATE VIEW read_model.nominal_decision AS
    SELECT p.*, d.decision_kind, d.title, d.excerpt, d.published_on, d.signed_on, d.effective_on,
           d.context_locator, d.context_excerpt, proof.locator,
           btrim(concat_ws(' ', person.given_name, person.family_name)) AS subject_name, b.publication_scope
    FROM read_model.projected_nominal_decision p
    JOIN ingestion.nominal_decision_observation d USING (observation_id)
    JOIN ingestion.batch b ON b.id = d.batch_id
    JOIN knowledge.scope_projection live
        ON (live.source, live.scope, live.revision) = (b.source, b.publication_scope, b.revision)
    JOIN ingestion.source_scope accepted
        ON (accepted.source, accepted.scope, accepted.revision) = (live.source, live.scope, live.revision)
    JOIN ingestion.person_observation person
        ON (person.batch_id, person.source_entity_id) = (d.batch_id, d.person_key)
    CROSS JOIN LATERAL (SELECT locator FROM ingestion.public_observation WHERE id = p.observation_id LIMIT 1) proof
    CROSS JOIN LATERAL (SELECT FROM ingestion.public_observation WHERE id = person.observation_id LIMIT 1) holder;

    CREATE OR REPLACE VIEW read_model.source_excerpt AS
    SELECT observation_id, 'decision'::text AS kind, published_on, context_locator, excerpt, NULL::text AS filed_at
    FROM read_model.nominal_decision
    UNION ALL SELECT observation_id, 'interest', NULL, NULL, issuer_name, filed_value FROM read_model.interest
    UNION ALL SELECT observation_id, 'declaration', NULL, NULL, NULL, filed_value FROM read_model.declaration;
END
$schema$;

ALTER TABLE ingestion.nominal_decision_observation ADD COLUMN nor text, ADD COLUMN government_role text;

CREATE VIEW read_model.jorf_decision AS
SELECT d.*, detail.nor, detail.government_role, detail.extracted_role_title, detail.cabinet_issuer
FROM read_model.nominal_decision d
JOIN ingestion.nominal_decision_observation detail USING (observation_id)
WHERE d.source = 'jorf';

CREATE FUNCTION read_model.jorf_stock_is_public(edition bigint) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.batch b
        JOIN read_model.directory_current_revision current ON (current.source, current.revision) = (b.source, b.revision)
        CROSS JOIN LATERAL (
            SELECT FROM read_model.projected_nominal_decision p
            CROSS JOIN LATERAL (
                SELECT FROM read_model.jorf_decision visible WHERE visible.observation_id = p.observation_id LIMIT 1
            ) proof
            WHERE p.document_id = b.document_id LIMIT 1
        ) live
        WHERE b.document_id = edition AND b.source = 'jorf' AND b.coverage_start IS NOT NULL AND b.coverage_end IS NOT NULL
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document hidden WHERE hidden.id = edition)
    );
$$;

CREATE OR REPLACE VIEW read_model.jorf_coverage AS
SELECT DISTINCT ON (b.coverage_start, b.coverage_end)
       ingestion.legacy_public_document_key(d.source, d.external_id, d.version, d.sha256) AS document_id,
       b.coverage_start, b.coverage_end, d.external_id AS filename
FROM ingestion.batch b
JOIN ingestion.document d ON d.id = b.document_id
WHERE b.source = 'jorf' AND read_model.jorf_stock_is_public(d.id)
ORDER BY b.coverage_start, b.coverage_end, b.edition_order DESC, b.revision DESC;

-- One search entry can have several independent pieces of evidence.
CREATE FUNCTION read_model.recheck_jorf_identity() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM ingestion.link_jorf_withdrawals(NULL, NEW.external_id);

    WITH affected AS MATERIALIZED (
        SELECT i.entity_id, i.observation_id
        FROM read_model.projected_identity i
        WHERE i.source = 'jorf' AND (
            i.document_id IN (SELECT id FROM ingestion.withdrawn_document WHERE source = 'jorf' AND withdrawal_key = NEW.external_id)
            OR i.observation_id IN (SELECT observation_id FROM ingestion.observation_withdrawal_key
                                    WHERE scope = 'document' AND external_id = NEW.external_id)
        )
    )
    UPDATE read_model.projected_identity AS entry
    SET display_name = btrim(detail.display_name), normalized_name = detail.normalized_name,
        observation_id = other.id, external_id = other.external_id, source_record_id = other.source_record_id,
        revision = other.revision, document_id = other.document_id, document_key = other.document_key
    FROM affected
    CROSS JOIN LATERAL (
        SELECT proof.id, proof.external_id, proof.source_record_id, b.revision, b.document_id, d.external_id AS document_key
        FROM knowledge.identity_evidence e
        JOIN ingestion.public_observation proof ON proof.id = e.observation_id
        JOIN ingestion.batch b ON b.id = proof.batch_id
        JOIN read_model.directory_current_revision current ON (current.source, current.revision) = (b.source, b.revision)
        JOIN ingestion.document d ON d.id = b.document_id
        WHERE e.entity_id = affected.entity_id AND e.observation_id <> affected.observation_id
          AND b.native_publication AND starts_with(b.publication_scope, 'stock:')
        ORDER BY e.observation_id LIMIT 1
    ) AS other
    CROSS JOIN LATERAL (
        SELECT display_name, normalized_name FROM knowledge.identity_observation
        WHERE observation_id = other.id LIMIT 1
    ) AS detail
    WHERE entry.entity_id = affected.entity_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_jorf_support AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW WHEN (NEW.source = 'jorf' AND NEW.scope = 'document')
EXECUTE FUNCTION read_model.recheck_jorf_identity();

CREATE FUNCTION read_model.project_jorf_decisions(import_id uuid) RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.nominal_decision(observation_id, subject_id)
    SELECT d.observation_id, holder.entity_id
    FROM ingestion.nominal_decision_observation d
    JOIN ingestion.person_observation p
        ON (p.batch_id, p.source_entity_id) = (d.batch_id, d.person_key)
    JOIN knowledge.identity_evidence holder ON holder.observation_id = p.observation_id
    WHERE d.batch_id = import_id
    ON CONFLICT (observation_id) DO NOTHING;

    INSERT INTO read_model.projected_nominal_decision(observation_id, subject_id, normalized_name, text_id,
        article_id, document_id, document_key, source_record_id, external_id, source, revision)
    SELECT d.observation_id, holder.subject_id, p.normalized_name, d.text_id, d.article_id,
           doc.id, doc.external_id, proof.source_record_id, proof.external_id, b.source, b.revision
    FROM ingestion.nominal_decision_observation d
    JOIN knowledge.nominal_decision holder USING (observation_id)
    JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (d.batch_id, d.person_key)
    JOIN ingestion.observation proof ON proof.id = d.observation_id AND proof.visibility = 'public'
    JOIN ingestion.batch b ON b.id = d.batch_id
    JOIN ingestion.document doc ON doc.id = b.document_id
    WHERE d.batch_id = import_id
    ON CONFLICT (observation_id) DO NOTHING;
$$;

-- The same appointment can be read in both a complete stock and a historical window.
CREATE OR REPLACE VIEW read_model.secondary_document_position AS
SELECT observation_id, primary_observation_id
FROM (
    SELECT reviewed.id AS observation_id,
           first_value(coalesce(native.observation_id, reviewed.id)) OVER (
               PARTITION BY s.source, s.scope, s.fact_key
               ORDER BY native.observation_id NULLS LAST, s.admitted_at, s.external_id
           ) AS primary_observation_id
    FROM knowledge.document_support s
    JOIN knowledge.scope_projection p ON (p.source, p.scope) = (s.source, s.scope)
    JOIN ingestion.batch b ON (b.source, b.revision) = (p.source, p.revision)
    JOIN ingestion.public_observation reviewed ON (reviewed.batch_id, reviewed.external_id) = (b.id, s.external_id)
    JOIN ingestion.position_observation detail ON detail.observation_id = reviewed.id
    LEFT JOIN LATERAL (
        SELECT origin.observation_id
        FROM ingestion.observation saved
        JOIN knowledge.source_projection current ON current.source = s.source
        JOIN ingestion.batch edition ON (edition.source, edition.revision) = (current.source, current.revision)
        JOIN ingestion.observation same_key ON (same_key.batch_id, same_key.external_id) = (edition.id, saved.external_id)
        CROSS JOIN LATERAL (
            SELECT observation_id, title FROM read_model.supported_position WHERE observation_id = same_key.id LIMIT 1
        ) origin
        JOIN ingestion.position_observation item ON item.observation_id = origin.observation_id
        LEFT JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id)
            = (item.batch_id, item.organization_key)
        WHERE s.reviewed_field_id IS NOT NULL AND saved.id = s.original_observation_id
          AND (item.person_key, same_key.source_record_id) = (detail.person_key, saved.source_record_id)
          AND origin.title = detail.title
          AND employer.display_name IS NOT DISTINCT FROM s.approved ->> 'Organization'
          AND (item.effective_from, item.effective_from_precision, item.effective_to, item.effective_to_precision)
              IS NOT DISTINCT FROM
              (detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision)
        LIMIT 1
    ) native ON true
    WHERE s.withdrawn_at IS NULL
) ranked
WHERE observation_id <> primary_observation_id
UNION ALL
SELECT candidate.observation_id, earlier.observation_id
FROM read_model.projected_position candidate
CROSS JOIN LATERAL (
    SELECT p.observation_id FROM read_model.projected_position p
    CROSS JOIN LATERAL (
        SELECT FROM ingestion.public_observation WHERE id = p.observation_id LIMIT 1
    ) proof
    WHERE p.source = 'jorf' AND p.person_id = candidate.person_id AND p.observation_id < candidate.observation_id
      AND p.organization_id = candidate.organization_id AND p.external_id = candidate.external_id
    ORDER BY p.observation_id LIMIT 1
) earlier
WHERE candidate.source = 'jorf';
