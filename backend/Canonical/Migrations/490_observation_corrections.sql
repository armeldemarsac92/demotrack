-- Delivery, reconstruction, withdrawal and a corrected edition all choose
-- the first still-public observation of an identity. A receipt that has not
-- been published cannot supply the replacement for a lost proof.
CREATE FUNCTION read_model.project_identities(incoming uuid, retired bigint[] DEFAULT NULL, restored bigint[] DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    replacements bigint[];
    changed uuid[];
    dependent bigint[];
BEGIN
    IF retired IS NOT NULL THEN
        WITH removed AS (
            DELETE FROM read_model.projected_identity WHERE observation_id = ANY(retired)
            RETURNING entity_id
        ), missing AS (
            SELECT entity_id FROM removed
            UNION
            -- A historical selection may have omitted this subject altogether.
            SELECT d.subject_id FROM read_model.projected_nominal_decision d
            WHERE d.observation_id = ANY(restored) AND NOT EXISTS (
                SELECT FROM read_model.projected_identity WHERE entity_id = d.subject_id)
        )
        SELECT array_agg(remaining.observation_id), array_agg(missing.entity_id) INTO replacements, changed FROM missing
        CROSS JOIN LATERAL (
            SELECT e.observation_id
            FROM knowledge.identity_evidence e
            JOIN ingestion.public_observation proof ON proof.id = e.observation_id
            JOIN ingestion.batch b ON b.id = proof.batch_id
            JOIN read_model.directory_current_revision current ON (current.source, current.revision) = (b.source, b.revision)
            WHERE e.entity_id = missing.entity_id AND (b.publication_mode = 'overlapping' OR EXISTS (
                SELECT FROM read_model.projected_nominal_decision p
                WHERE p.subject_id = missing.entity_id AND p.source = b.source AND p.revision = b.revision))
            ORDER BY b.revision, e.observation_id LIMIT 1
        ) remaining;
        IF replacements IS NULL THEN RETURN; END IF;
    ELSIF EXISTS (SELECT FROM ingestion.overlapping_edition WHERE id = incoming AND replayable) THEN
        -- An earlier receipt can be delivered last.
        WITH displaced AS (
            DELETE FROM read_model.projected_identity previous
            USING knowledge.identity_evidence e, ingestion.observation proof, ingestion.batch b
            WHERE b.id = incoming AND proof.batch_id = b.id AND e.observation_id = proof.id AND e.entity_id = previous.entity_id
              AND (NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = previous.observation_id)
                   OR ((b.revision, proof.id) < (previous.revision, previous.observation_id) AND EXISTS (
                       SELECT FROM ingestion.public_observation WHERE id = proof.id)))
            RETURNING previous.entity_id
        )
        SELECT array_agg(entity_id) INTO changed FROM displaced;
    END IF;

    INSERT INTO read_model.projected_identity (
        entity_id, kind, display_name, normalized_name, observation_id, external_id, source_record_id,
        source, source_entity_id, revision, document_id, document_key)
    SELECT e.entity_id, detail.kind, btrim(detail.display_name), detail.normalized_name, o.id,
           o.external_id, o.source_record_id, b.source, detail.source_entity_id, b.revision,
           d.id, d.external_id
    FROM knowledge.identity_observation detail
    JOIN knowledge.identity_evidence e USING (observation_id)
    JOIN ingestion.batch b ON b.id = detail.batch_id
    JOIN ingestion.document d ON d.id = b.document_id
    CROSS JOIN LATERAL (
        SELECT id, external_id, source_record_id FROM ingestion.public_observation
        WHERE id = detail.observation_id LIMIT 1
    ) o
    WHERE (detail.batch_id = incoming OR detail.observation_id = ANY(replacements))
      AND (b.publication_mode <> 'overlapping' OR NOT EXISTS (
        SELECT FROM read_model.projected_identity previous WHERE previous.entity_id = e.entity_id));

    IF changed IS NOT NULL THEN
        -- Every promoted institution must have its attested identifier
        -- before rebuilding a position from any of the affected editions.
        PERFORM knowledge.index_candidates(o.batch_id)
        FROM read_model.projected_identity i JOIN ingestion.observation o ON o.id = i.observation_id
        WHERE i.entity_id = ANY(changed)
        GROUP BY o.batch_id;

        -- Positions attested in another edition may use the former name or
        -- institution. Rebuild only their keys and those of the new holders.
        SELECT array_agg(observation_id) INTO dependent FROM read_model.projected_position
        WHERE person_id = ANY(changed) OR organization_id = ANY(changed);
        DELETE FROM knowledge.reconciliation_candidate_evidence
        WHERE visibility_scope = 'public' AND target_kind IN ('person', 'concept', 'episode')
          AND observation_id = ANY(dependent);
        PERFORM knowledge.index_candidates(o.batch_id)
        FROM ingestion.observation o WHERE o.id = ANY(dependent)
        GROUP BY o.batch_id;
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.recheck_overlapping_identity() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    retired bigint[];
BEGIN
    IF NOT EXISTS (SELECT FROM ingestion.overlapping_edition WHERE source = NEW.source AND replayable) THEN
        RETURN NULL;
    END IF;

    SELECT array_agg(i.observation_id) INTO retired FROM read_model.projected_identity i
    WHERE i.source = NEW.source AND (
        (NEW.scope = 'document' AND i.document_id IN (
            SELECT id FROM ingestion.withdrawn_document
            WHERE source = NEW.source AND withdrawal_key = NEW.external_id))
        OR (NEW.scope = 'observation' AND NEW.external_id IN (i.external_id, i.source_record_id))
        OR i.observation_id IN (SELECT observation_id FROM ingestion.observation_withdrawal_key
                                WHERE scope = NEW.scope AND external_id = NEW.external_id)
    );
    IF retired IS NOT NULL THEN PERFORM read_model.project_identities(NULL, retired); END IF;
    RETURN NULL;
END;
$$;

-- Only the historical adapter can identify an earlier decision displaced by
-- a selected reading. Reuse the normal writer for those exact observations.
DROP FUNCTION read_model.project_nominal_decisions(uuid);
CREATE FUNCTION read_model.project_nominal_decisions(import_id uuid, restored bigint[] DEFAULT NULL) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    IF restored IS NULL THEN
        INSERT INTO knowledge.nominal_decision(observation_id, subject_id)
        SELECT d.observation_id, holder.entity_id
        FROM ingestion.nominal_decision_observation d
        JOIN ingestion.person_observation p
            ON (p.batch_id, p.source_entity_id) = (d.batch_id, d.person_key)
        JOIN knowledge.identity_evidence holder ON holder.observation_id = p.observation_id
        WHERE d.batch_id = import_id
        ON CONFLICT (observation_id) DO NOTHING;
    ELSE
        -- A displaced proof and its participant must both still be public.
        SELECT array_agg(d.observation_id) INTO restored
        FROM ingestion.nominal_decision_observation d
        JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (d.batch_id, d.person_key)
        CROSS JOIN LATERAL (SELECT FROM ingestion.public_observation WHERE id = d.observation_id LIMIT 1) decision
        CROSS JOIN LATERAL (SELECT FROM ingestion.public_observation WHERE id = p.observation_id LIMIT 1) person
        WHERE d.observation_id = ANY(restored);
    END IF;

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
    WHERE d.batch_id = import_id OR d.observation_id = ANY(restored)
    ON CONFLICT (observation_id) DO NOTHING;
END;
$$;

-- Unlike a permanent withdrawal, a correction affects these observations only.
-- The caller supplies the invalid proofs and their dependencies in the same
-- transaction as acceptance. Never allow one source to correct another.
CREATE FUNCTION ingestion.supersede_observations(incoming uuid, invalid bigint[], restored bigint[] DEFAULT NULL)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    provider text;
    retired bigint[];
    offices text[];
    mandates uuid[];
BEGIN
    IF coalesce(cardinality(invalid), 0) = 0 THEN RETURN; END IF;
    SELECT b.source INTO STRICT provider
    FROM ingestion.batch b JOIN ingestion.source s ON s.key = b.source
    WHERE b.id = incoming FOR NO KEY UPDATE OF s;
    IF EXISTS (
        SELECT FROM ingestion.observation o JOIN ingestion.batch b ON b.id = o.batch_id
        WHERE o.id = ANY(invalid || restored) AND b.source <> provider
    ) THEN
        RAISE EXCEPTION 'A correction may only affect observations from its own source';
    END IF;

    WITH revoked AS (
        UPDATE ingestion.observation SET visibility = 'restricted'
        WHERE id = ANY(invalid) AND visibility = 'public'
        RETURNING id
    )
    SELECT array_agg(id) INTO retired FROM revoked;
    IF retired IS NULL THEN RETURN; END IF;

    -- Historical projections can predate the visibility check on these rows.
    DELETE FROM read_model.projected_position WHERE observation_id = ANY(retired);
    DELETE FROM read_model.projected_relationship WHERE observation_id = ANY(retired);
    DELETE FROM read_model.projected_nominal_decision WHERE observation_id = ANY(retired);
    IF restored IS NOT NULL THEN PERFORM read_model.project_nominal_decisions(NULL, restored); END IF;
    PERFORM read_model.project_identities(NULL, retired, restored);

    WITH removed AS (
        DELETE FROM knowledge.reconciliation_candidate_evidence
        WHERE visibility_scope = 'public' AND observation_id = ANY(retired)
        RETURNING block_kind, block_value
    )
    SELECT array_agg(DISTINCT block_value::jsonb ->> 0) INTO offices
    FROM removed WHERE block_kind = 'cited-assignment';
    -- Only the actually restored readings may support (or end) an assignment.
    PERFORM knowledge.index_assignments(d.batch_id, NULL)
    FROM ingestion.nominal_decision_observation d
    JOIN read_model.projected_nominal_decision current USING (observation_id)
    JOIN ingestion.assignment_proof evidence USING (observation_id)
    WHERE d.observation_id = ANY(restored) GROUP BY d.batch_id;
    PERFORM knowledge.reconcile_assignments(offices);
    SELECT array_agg(DISTINCT batch_id) INTO mandates FROM ingestion.position_observation
    WHERE observation_id = ANY(retired) AND mandate_basis IS NOT NULL;
    IF mandates IS NOT NULL THEN
        PERFORM knowledge.reconcile_mandates(mandates);
    END IF;
END;
$$;

-- V could replace a selected article without retaining every subject in
-- its public projection. Keep those original readings eligible for mapping
-- and for restoration only until a subsequent edition replaces the article.
CREATE VIEW ingestion.displaced_nominal_decision AS
SELECT selected.observation_id AS selection_id, original.observation_id
FROM ingestion.batch patch
JOIN ingestion.nominal_decision_observation selected ON selected.batch_id = patch.id
JOIN ingestion.batch stock ON stock.id = (to_jsonb(patch) ->> 'jorf_stock_article_base_id')::uuid
CROSS JOIN LATERAL (
    SELECT observation_id, article_id FROM ingestion.nominal_decision_observation
    WHERE (batch_id, article_id, text_id) = (stock.id, selected.article_id, selected.text_id) OFFSET 0
) original
WHERE patch.publication_mode = 'stock_articles' AND patch.source = stock.source AND NOT EXISTS (
    SELECT FROM ingestion.nominal_article_scope s JOIN ingestion.batch later ON later.id = s.batch_id
    WHERE s.article_id = original.article_id AND later.publication_mode = 'incremental'
      AND later.source = stock.source AND later.edition_order > stock.edition_order);

CREATE OR REPLACE FUNCTION ingestion.apply_jorf_changes(incoming uuid) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    outdated bigint[];
    baseline bigint[];
BEGIN
    -- A corrected issuer invalidates the signed mandate, not the
    -- independently cited appointment clause. Leave missing evidence alone.
    WITH issuers AS (
        UPDATE ingestion.nominal_decision_observation p
        SET superseded_issuer = p.cabinet_issuer, cabinet_issuer = NULL
        FROM ingestion.nominal_text_scope version
        JOIN ingestion.batch change ON change.id = version.batch_id, ingestion.batch proof
        WHERE (version.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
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
        WHERE (r.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
          AND change.edition_order >= coalesce(proof.edition_order, p.published_on::timestamp)
        UNION
        -- A complete, matched article can change text or contradict a passage.
        -- A missed extraction of a still cited passage is not a correction.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_article_scope article
        JOIN ingestion.batch change ON change.id = article.batch_id
        JOIN ingestion.nominal_decision_observation p USING (article_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        WHERE (article.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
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
        WHERE (version.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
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
    )
    SELECT array_agg(DISTINCT observation_id) INTO outdated FROM affected;
    IF outdated IS NULL THEN RETURN; END IF;

    SELECT array_agg(DISTINCT original.observation_id) INTO baseline
    FROM ingestion.displaced_nominal_decision original
    JOIN read_model.projected_nominal_decision selected ON selected.observation_id = original.selection_id
    WHERE original.selection_id = ANY(outdated);

    PERFORM ingestion.supersede_observations(incoming, outdated, baseline);
END;
$$;
