-- The decision is supported by its normalized answer and its independently
-- reviewed attribution. A revocation of either invalidates this support alone.
ALTER TABLE ingestion.nominal_decision_observation ADD COLUMN review_binding_id uuid
    REFERENCES knowledge.document_analysis_binding(binding_id);
CREATE INDEX nominal_decision_review ON ingestion.nominal_decision_observation (review_binding_id)
    WHERE review_binding_id IS NOT NULL;

CREATE OR REPLACE FUNCTION knowledge.retire_answer_observations() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    affected record;
    bindings uuid[];
    pending_only boolean := TG_TABLE_NAME = 'enrichment_request';
BEGIN
    IF NOT pending_only THEN
        bindings := ARRAY[OLD.binding_id];
    ELSIF OLD.kind = 'document-facts' THEN
        SELECT array_agg(binding_id) INTO bindings FROM knowledge.document_analysis_binding
        WHERE input_document_id = OLD.input_revision AND request_key = 'reading:' || OLD.request_key
          AND withdrawn_at IS NULL;
    ELSE
        SELECT array_agg(binding_id) INTO bindings FROM knowledge.document_analysis_binding
        WHERE (kind, request_key, input_revision, documentary_generation) =
            (OLD.kind, OLD.request_key, OLD.input_revision, OLD.documentary_generation)
          AND withdrawn_at IS NULL;
    END IF;
    IF bindings IS NULL THEN RETURN NULL; END IF;

    SELECT bindings || array_agg(child.binding_id) INTO bindings
    FROM knowledge.document_analysis_binding parent
    JOIN knowledge.document_analysis_binding child ON child.input_document_id = parent.input_document_id
    JOIN knowledge.document_analysis_attempt a ON a.id = child.attempt_id AND a.raw_attempt_id = parent.attempt_id
    WHERE parent.binding_id = ANY(bindings) AND child.withdrawn_at IS NULL;

    -- A new generation prevents a pending publication. Only an explicit
    -- withdrawal invalidates a decision already made public.
    FOR affected IN
        SELECT n.batch_id, array_agg(DISTINCT proof.id) AS ids
        FROM ingestion.nominal_decision_observation n
        JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (n.batch_id, n.person_key)
        CROSS JOIN LATERAL (
            VALUES (n.observation_id), (p.observation_id)
            UNION ALL
            SELECT linked.id FROM ingestion.observation_withdrawal_key k
            JOIN ingestion.observation linked ON linked.id = k.observation_id AND linked.batch_id = n.batch_id
                AND linked.kind IN ('position', 'organization')
            WHERE k.scope = 'observation' AND k.external_id = n.person_key
        ) proof(id)
        WHERE (n.analysis_binding_id = ANY(bindings) OR n.review_binding_id = ANY(bindings))
          AND (NOT pending_only OR NOT EXISTS (
              SELECT FROM knowledge.nominal_decision k WHERE k.observation_id = n.observation_id))
        GROUP BY n.batch_id
    LOOP
        PERFORM ingestion.supersede_observations(affected.batch_id, affected.ids);
    END LOOP;
    RETURN NULL;
END;
$$;

CREATE OR REPLACE TRIGGER retire_pending_answer AFTER UPDATE OF documentary_generation, input_revision, documentary_input, outcome
    ON knowledge.enrichment_request FOR EACH ROW
    WHEN ((OLD.outcome = 'analysis-ready' OR
          OLD.kind = 'document-facts' AND OLD.outcome IN ('documented', 'normalized', 'verified')) AND
        (OLD.documentary_generation, OLD.input_revision, OLD.documentary_input, OLD.outcome)
        IS DISTINCT FROM (NEW.documentary_generation, NEW.input_revision, NEW.documentary_input, NEW.outcome))
    EXECUTE FUNCTION knowledge.retire_answer_observations();
CREATE OR REPLACE TRIGGER retire_deleted_answer AFTER DELETE ON knowledge.enrichment_request
    FOR EACH ROW WHEN ((OLD.outcome = 'analysis-ready' OR
           OLD.kind = 'document-facts' AND OLD.outcome IN ('documented', 'normalized', 'verified'))) EXECUTE FUNCTION knowledge.retire_answer_observations();

-- An explicit denial has its own citation. Never infer one from a missing line.
ALTER TABLE ingestion.nominal_article_scope ADD COLUMN denied_delegations jsonb;
CREATE INDEX nominal_denied_delegations ON ingestion.nominal_article_scope(article_id)
    WHERE denied_delegations IS NOT NULL;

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
        -- A negative answer is local to the same holder and quoted paragraph.
        -- Apply it on either arrival order, including a late supplemental reading.
        SELECT p.observation_id, p.batch_id, p.person_key
        FROM ingestion.nominal_article_scope article
        JOIN ingestion.batch change ON change.id = article.batch_id
        JOIN ingestion.nominal_decision_observation p USING (article_id, text_id)
        JOIN ingestion.batch proof ON proof.id = p.batch_id
        JOIN ingestion.observation support ON support.id = p.observation_id
        JOIN ingestion.person_observation name ON (name.batch_id, name.source_entity_id) = (p.batch_id, p.person_key)
        WHERE article.denied_delegations IS NOT NULL AND p.decision_kind = 'delegation_signature'
          AND (article.batch_id = incoming OR p.batch_id = incoming) AND proof.source = 'jorf' AND change.source = proof.source
          AND change.edition_order >= coalesce(proof.edition_order, p.published_on::timestamp)
          AND EXISTS (
              SELECT FROM unnest(ARRAY['', split_part(support.locator, ' :: ', -1)]) suffix
              JOIN knowledge.document_analysis_binding review
                ON review.binding_id = (article.denied_delegations ->> encode(sha256(convert_to(
                    btrim(concat_ws(' ', name.given_name, name.family_name)) || E'\n' || p.excerpt || suffix, 'UTF8')), 'hex'))::uuid
              WHERE review.withdrawn_at IS NULL)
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
                  NOT ingestion.cites_passage(article.citations, article.citations_ordered, p.title, p.excerpt)
                  OR p.context_excerpt IS NOT NULL AND CASE WHEN p.review_binding_id IS NOT NULL THEN
                      -- Recheck only the cited passages at their offsets from the named line.
                      -- A neighbouring entry can change without cancelling this delegation.
                      NOT EXISTS (
                          SELECT FROM knowledge.document_analysis_binding b
                          JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                          JOIN ingestion.document doc ON doc.id = b.input_document_id
                          CROSS JOIN unnest(array_positions(article.citations,
                              sha256(convert_to(p.title || E'\n' || p.excerpt, 'UTF8')))) AS anchor
                          WHERE b.binding_id = p.review_binding_id AND NOT EXISTS (
                              SELECT FROM jsonb_array_elements(a.anchored_facts->0->'preuves') citation
                              CROSS JOIN LATERAL (SELECT (citation->>'passage')::int AS line) cited
                              WHERE line > 1 AND article.citations[anchor + line - (a.anchored_facts->0->>'passage')::int]
                                  IS DISTINCT FROM sha256(convert_to(p.title || E'\n' || btrim(regexp_replace(
                                      doc.analysis_input->'Passages'->>(line-1), '[[:space:]  ]+', ' ', 'g')), 'UTF8'))))
                  ELSE
                      NOT ingestion.cites_passage(article.citations, article.citations_ordered, p.title, p.context_excerpt)
                      OR article.collective_citations IS NOT NULL
                         AND EXISTS (SELECT FROM knowledge.document_analysis_binding b
                                     WHERE b.binding_id = p.analysis_binding_id AND starts_with(b.request_key, 'reading:'))
                         AND NOT sha256(convert_to(p.context_excerpt || E'\n' || p.excerpt, 'UTF8')) = ANY(article.collective_citations)
                  END)))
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
          AND (p.analysis_binding_id IS NOT NULL OR proof.publication_mode = 'stock_articles' OR d.version LIKE '%:articles:%')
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
