-- Reuse the publisher's article, version and removal scopes on both schema histories.
CREATE TABLE IF NOT EXISTS ingestion.nominal_article_scope (
    batch_id uuid NOT NULL REFERENCES ingestion.batch,
    text_id text NOT NULL CHECK (text_id ~ '^JORFTEXT[0-9]{12}$'),
    article_id text NOT NULL CHECK (article_id ~ '^JORFARTI[0-9]{12}$'),
    published_on date NOT NULL,
    PRIMARY KEY (batch_id, text_id, article_id)
);
ALTER TABLE ingestion.nominal_article_scope ADD COLUMN citations bytea[];
CREATE INDEX IF NOT EXISTS nominal_article_scope_article_idx ON ingestion.nominal_article_scope(article_id, batch_id);

CREATE TABLE IF NOT EXISTS ingestion.nominal_text_scope (
    batch_id uuid NOT NULL REFERENCES ingestion.batch,
    text_id text NOT NULL CHECK (text_id ~ '^JORFTEXT[0-9]{12}$'),
    published_on date NOT NULL,
    PRIMARY KEY (batch_id, text_id)
);
ALTER TABLE ingestion.nominal_text_scope ADD COLUMN title_hash bytea, ADD COLUMN signed_on date, ADD COLUMN nor text;
ALTER TABLE ingestion.nominal_text_scope ADD COLUMN issuer_hash bytea;
-- Keep the original citation for audit when a later signer contradicts it.
ALTER TABLE ingestion.nominal_decision_observation ADD COLUMN superseded_issuer jsonb;
CREATE INDEX IF NOT EXISTS nominal_text_scope_text_idx ON ingestion.nominal_text_scope(text_id, batch_id);
CREATE INDEX nominal_proof_article ON ingestion.nominal_decision_observation(article_id);
CREATE INDEX nominal_proof_text ON ingestion.nominal_decision_observation(text_id);

-- An archive key remains a withdrawal key across reader versions.
CREATE OR REPLACE FUNCTION ingestion.edition_keys(producer text, ref text, version text, digest text, url text)
RETURNS text[] LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
    SELECT ingestion.document_withdrawal_keys(producer, ref, version, digest)
        || ARRAY[nullif(url, ''), legacy, original, original || ':mandates-v3', original || ':mandates-v4']
        || CASE WHEN producer = 'jorf' AND split_part(version, ':', 3) IN ('stock', 'daily')
                THEN ARRAY[split_part(legacy, ':rules:', 1),
                           split_part(legacy, ':rules:', 1) || ':rules:' || split_part(version, ':', 2)]
                ELSE ARRAY[]::text[] END
    FROM (SELECT ingestion.legacy_public_document_key(producer, ref, version, digest) AS legacy) AS supplied
    CROSS JOIN LATERAL (SELECT substring(legacy FROM '^(.+):mandates-v5$') AS original) AS historical;
$$;

-- A new archive can corroborate an already represented person. It is
-- discoverable through its own decision, even if the directory kept an older proof.
CREATE OR REPLACE VIEW read_model.source_document_projected_proof AS
SELECT document_id, observation_id FROM read_model.projected_identity
UNION ALL SELECT document_id, observation_id FROM read_model.projected_position
UNION ALL SELECT document_id, observation_id FROM read_model.projected_relationship
UNION ALL SELECT document_id, observation_id FROM read_model.projected_nominal_decision;

-- The source lock orders acceptance and projection. The publisher's timestamp
-- orders the evidence. Recheck both the arriving proofs and the objects it changes.
CREATE FUNCTION ingestion.apply_jorf_changes(incoming uuid) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    retired bigint[];
    offices text[];
    mandates uuid[];
BEGIN
    -- A corrected issuer invalidates the signed mandate, not the
    -- independently cited appointment clause. Leave missing evidence alone.
    WITH issuers AS (
        UPDATE ingestion.nominal_decision_observation p
        SET superseded_issuer = p.cabinet_issuer, cabinet_issuer = NULL
        FROM ingestion.nominal_text_scope version
        JOIN ingestion.batch change ON change.id = version.batch_id, ingestion.batch proof
        WHERE (version.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf'
          AND proof.id = p.batch_id AND change.edition_order > proof.edition_order
          AND p.text_id = version.text_id AND p.cabinet_issuer IS NOT NULL AND version.issuer_hash IS NOT NULL
          AND version.issuer_hash <> sha256(convert_to(regexp_replace(
              (p.cabinet_issuer ->> 'authorityExcerpt') || ' ' || (p.cabinet_issuer ->> 'signatureExcerpt'),
              '[[:space:]  ]+', ' ', 'g'), 'UTF8'))
        RETURNING p.batch_id, p.person_key
    ), invalid AS MATERIALIZED (
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.jorf_removed_nominal_object r
        JOIN ingestion.batch change ON change.id = r.batch_id
        JOIN ingestion.nominal_decision_observation p ON p.article_id = r.object_id OR p.text_id = r.object_id
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        WHERE (r.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf'
          AND change.edition_order >= coalesce(proof.edition_order, p.published_on::timestamp)
        UNION
        -- A complete, matched article can change text or contradict a passage.
        -- A missed extraction of a still cited passage is not a correction.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_article_scope article
        JOIN ingestion.batch change ON change.id = article.batch_id
        JOIN ingestion.nominal_decision_observation p USING (article_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        WHERE (article.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf'
          AND change.publication_mode <> 'stock_articles'
          AND change.edition_order > coalesce(proof.edition_order, p.published_on::timestamp)
          -- Legacy V revisions replaced the cited article explicitly and
          -- predate fingerprints. Never restore an earlier reading over one.
          AND (change.publication_mode = 'incremental' AND article.citations IS NULL
              OR article.text_id <> p.text_id OR article.published_on <> p.published_on OR (
              cardinality(article.citations) > 0 AND (
                  sha256(convert_to(p.title || E'\n' || p.excerpt, 'UTF8')) <> ALL(article.citations)
                  OR sha256(convert_to(p.title || E'\n' || p.context_excerpt, 'UTF8')) <> ALL(article.citations))))
        UNION
        -- Recheck selected interpretations only when the publisher contradicts
        -- the cited version. An absent attribute never invalidates a proof.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_text_scope version
        JOIN ingestion.batch change ON change.id = version.batch_id
        JOIN ingestion.nominal_decision_observation p USING (text_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        JOIN ingestion.document d ON d.id = proof.document_id
        WHERE (version.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf'
          AND (proof.publication_mode = 'stock_articles' OR d.version LIKE '%:articles:%')
          AND change.edition_order > proof.edition_order
          AND (version.published_on <> p.published_on OR version.title_hash <> sha256(convert_to(p.title, 'UTF8'))
               OR version.signed_on <> p.signed_on OR version.nor <> p.nor)
    ), affected AS (
        SELECT observation_id FROM invalid
        UNION ALL
        SELECT person.observation_id FROM invalid i
        JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (i.batch_id, i.person_key)
        UNION ALL
        SELECT linked.id
        FROM (
            SELECT batch_id, person_key FROM invalid
            UNION ALL SELECT * FROM issuers
        ) i
        JOIN ingestion.observation_withdrawal_key k ON k.scope = 'observation' AND k.external_id = i.person_key
        JOIN ingestion.observation linked ON linked.id = k.observation_id AND linked.batch_id = i.batch_id
            AND linked.kind IN ('position', 'organization')
    ), revoked AS (
        UPDATE ingestion.observation SET visibility = 'restricted'
        WHERE id IN (SELECT observation_id FROM affected) AND visibility = 'public'
        RETURNING id
    )
    SELECT array_agg(id) INTO retired FROM revoked;
    IF retired IS NULL THEN
        RETURN;
    END IF;

    -- The unscoped projection restored from V predates visibility checks on
    -- these rows. Retire only affected proofs, including their derived roles.
    DELETE FROM read_model.projected_position WHERE observation_id = ANY(retired);

    -- Only a selection that actually occupied the projection can expose a
    -- still valid baseline when superseded. Do not revive an older revision.
    IF EXISTS (
        SELECT FROM ingestion.nominal_decision_observation d JOIN ingestion.batch b ON b.id = d.batch_id
        WHERE d.observation_id = ANY(retired) AND b.publication_mode = 'stock_articles'
    ) THEN
        WITH replaced AS (
            DELETE FROM read_model.projected_nominal_decision WHERE observation_id = ANY(retired)
            RETURNING observation_id
        ), originals AS MATERIALIZED (
            SELECT DISTINCT b.jorf_stock_article_base_id AS batch_id, d.article_id, d.text_id
            FROM ingestion.nominal_decision_observation d JOIN ingestion.batch b ON b.id = d.batch_id
            JOIN replaced ON replaced.observation_id = d.observation_id
            WHERE b.publication_mode = 'stock_articles'
        )
        INSERT INTO read_model.projected_nominal_decision(observation_id, subject_id, normalized_name, text_id,
            article_id, document_id, document_key, source_record_id, external_id, source, revision)
        SELECT p.observation_id, k.subject_id, person.normalized_name, p.text_id, p.article_id, d.id,
               d.external_id, proof.source_record_id, proof.external_id, b.source, b.revision
        FROM originals o
        JOIN ingestion.batch b ON b.id = o.batch_id
        JOIN ingestion.document d ON d.id = b.document_id
        JOIN ingestion.nominal_decision_observation p
          ON (p.batch_id, p.article_id, p.text_id) = (o.batch_id, o.article_id, o.text_id)
        JOIN knowledge.nominal_decision k USING (observation_id)
        JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (p.batch_id, p.person_key)
        CROSS JOIN LATERAL (SELECT * FROM ingestion.public_observation WHERE id = p.observation_id LIMIT 1) proof
        CROSS JOIN LATERAL (SELECT FROM ingestion.public_observation WHERE id = person.observation_id LIMIT 1) holder
        WHERE NOT EXISTS (
            SELECT FROM ingestion.nominal_article_scope s JOIN ingestion.batch later ON later.id = s.batch_id
            WHERE s.article_id = p.article_id AND later.publication_mode = 'incremental'
              AND later.edition_order > b.edition_order)
        ON CONFLICT DO NOTHING;
    ELSE
        DELETE FROM read_model.projected_nominal_decision WHERE observation_id = ANY(retired);
    END IF;

    WITH lost AS (
        DELETE FROM read_model.projected_identity WHERE observation_id = ANY(retired)
        RETURNING entity_id
    )
    INSERT INTO read_model.projected_identity(entity_id, kind, display_name, normalized_name, observation_id,
        external_id, source_record_id, source, source_entity_id, revision, document_id, document_key)
    SELECT lost.entity_id, detail.kind, btrim(detail.display_name), detail.normalized_name, other.id,
           other.external_id, other.source_record_id, other.source, detail.source_entity_id, other.revision,
           other.document_id, other.document_key
    FROM lost
    CROSS JOIN LATERAL (
        SELECT proof.id, proof.external_id, proof.source_record_id, b.source, b.revision, b.document_id,
               d.external_id AS document_key
        FROM knowledge.identity_evidence e
        JOIN ingestion.public_observation proof ON proof.id = e.observation_id
        JOIN ingestion.batch b ON b.id = proof.batch_id
        JOIN read_model.directory_current_revision current ON (current.source, current.revision) = (b.source, b.revision)
        JOIN ingestion.document d ON d.id = b.document_id
        WHERE e.entity_id = lost.entity_id AND (b.publication_mode = 'overlapping' OR EXISTS (
            SELECT FROM read_model.projected_nominal_decision p
            WHERE p.subject_id = e.entity_id AND p.source = b.source AND p.revision = b.revision))
        ORDER BY b.edition_order DESC, e.observation_id LIMIT 1
    ) other
    JOIN knowledge.identity_observation detail ON detail.observation_id = other.id;

    WITH removed AS (
        DELETE FROM knowledge.reconciliation_candidate_evidence
        WHERE visibility_scope = 'public' AND observation_id = ANY(retired)
        RETURNING block_kind, block_value
    )
    SELECT array_agg(DISTINCT block_value::jsonb ->> 0) INTO offices
    FROM removed WHERE block_kind = 'cited-assignment';
    PERFORM knowledge.reconcile_assignments(offices);
    SELECT array_agg(DISTINCT batch_id) INTO mandates FROM ingestion.position_observation
    WHERE observation_id = ANY(retired) AND mandate_basis IS NOT NULL;
    IF mandates IS NOT NULL THEN
        PERFORM knowledge.reconcile_mandates(mandates);
    END IF;
END;
$$;
