CREATE OR REPLACE FUNCTION knowledge.reconciliation_candidates(scope text, target text,
    blocks knowledge.reconciliation_block_key[], excluded_representative text DEFAULT NULL)
RETURNS TABLE (representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE plpgsql STABLE AS $$
DECLARE
    block record;
    hit record;
    cursor_representative text;
    seen text[] := '{}';
BEGIN
    <<search_blocks>>
    FOR block IN
        SELECT kind, value FROM unnest(blocks) WITH ORDINALITY AS requested(kind, value, priority)
        GROUP BY kind, value ORDER BY min(priority)
    LOOP
        cursor_representative := '';
        LOOP
            SELECT evidence.representative, evidence.observation_id INTO hit
            FROM knowledge.reconciliation_candidate_evidence AS evidence
            WHERE (evidence.visibility_scope, evidence.target_kind, evidence.block_kind, evidence.block_value)
                  = (scope, target, block.kind, block.value)
              AND evidence.representative > cursor_representative
            ORDER BY evidence.representative, evidence.observation_id
            LIMIT 1;
            EXIT WHEN NOT FOUND;

            -- Seek past this representative's other attestations in the same block.
            cursor_representative := hit.representative;
            CONTINUE WHEN hit.representative IS NOT DISTINCT FROM excluded_representative
                          OR hit.representative = ANY(seen);

            representative := hit.representative;
            observation_id := hit.observation_id;
            SELECT array_agg(DISTINCT requested.kind ORDER BY requested.kind) INTO matching_block_kinds
            FROM unnest(blocks) AS requested(kind, value)
            WHERE requested.kind = block.kind OR EXISTS (
                SELECT FROM knowledge.reconciliation_candidate_evidence AS evidence
                WHERE (evidence.visibility_scope, evidence.target_kind, evidence.block_kind, evidence.block_value,
                       evidence.representative) = (scope, target, requested.kind, requested.value, hit.representative)
            );
            RETURN NEXT;

            seen := array_append(seen, hit.representative);
            EXIT search_blocks WHEN cardinality(seen) = 21;
        END LOOP;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_reconciliation_appointments(affected_observations bigint[])
RETURNS bigint LANGUAGE plpgsql AS $$
DECLARE
    written bigint;
BEGIN
    IF coalesce(cardinality(affected_observations), 0) = 0 THEN
        RETURN 0;
    END IF;

    DELETE FROM knowledge.reconciliation_candidate_evidence
    WHERE visibility_scope = 'public' AND target_kind = 'appointment'
      AND observation_id = ANY(affected_observations);

    INSERT INTO knowledge.reconciliation_candidate_evidence
        (visibility_scope, target_kind, block_kind, block_value, representative, observation_id)
    SELECT 'public', 'appointment', block.kind, block.value, decision.observation_id::text, decision.observation_id
    FROM read_model.nominal_decision AS decision
    JOIN ingestion.observation AS observed ON observed.id = decision.observation_id AND observed.visibility = 'public'
    CROSS JOIN LATERAL (
        VALUES
            ('appointment-day', jsonb_build_array(decision.normalized_name, to_char(decision.effective_on, 'YYYY-MM-DD'))::text,
                decision.effective_on IS NOT NULL),
            ('appointment-day', jsonb_build_array(decision.normalized_name, to_char(decision.signed_on, 'YYYY-MM-DD'))::text,
                decision.signed_on IS NOT NULL AND decision.effective_on IS NULL),
            ('official-reference', jsonb_build_array(decision.normalized_name, decision.article_id)::text,
                decision.article_id <> ''),
            ('official-reference', jsonb_build_array(decision.normalized_name, decision.text_id)::text,
                decision.text_id <> ''),
            ('official-reference', jsonb_build_array(decision.normalized_name, decision.text_id || '#' || decision.article_id)::text,
                decision.text_id <> '' AND decision.article_id <> '')
    ) AS block(kind, value, present)
    WHERE decision.observation_id = ANY(affected_observations)
      AND decision.decision_kind = 'nomination' AND block.present
    ON CONFLICT DO NOTHING;

    GET DIAGNOSTICS written = ROW_COUNT;
    RETURN written;
END;
$$;

CREATE FUNCTION knowledge.retire_reconciliation_scope() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND NEW.revision = OLD.revision THEN
        RETURN NULL;
    END IF;

    DELETE FROM knowledge.reconciliation_candidate_evidence AS entry
    USING ingestion.batch AS batch, ingestion.nominal_decision_observation AS decision
    WHERE (batch.source, batch.publication_scope, batch.revision) = (OLD.source, OLD.scope, OLD.revision)
      AND decision.batch_id = batch.id AND entry.observation_id = decision.observation_id
      AND entry.visibility_scope = 'public' AND entry.target_kind = 'appointment';
    RETURN NULL;
END;
$$;

CREATE TRIGGER retire_reconciliation_scope
AFTER UPDATE OF revision OR DELETE ON ingestion.source_scope
FOR EACH ROW EXECUTE FUNCTION knowledge.retire_reconciliation_scope();

CREATE FUNCTION knowledge.retire_reconciliation_removed_nominal_objects() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.refresh_reconciliation_appointments(ARRAY(
        SELECT decision.observation_id
        FROM new_removals AS removal
        JOIN read_model.projected_nominal_decision AS decision
          ON decision.source = 'jorf' AND decision.text_id = removal.object_id
        WHERE removal.object_kind IN ('text_structure', 'text_version')
        UNION
        SELECT decision.observation_id
        FROM new_removals AS removal
        JOIN read_model.projected_nominal_decision AS decision
          ON decision.source = 'jorf' AND decision.article_id = removal.object_id
        WHERE removal.object_kind = 'article'
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER retire_reconciliation_removed_nominal_objects
AFTER INSERT ON ingestion.jorf_removed_nominal_object
REFERENCING NEW TABLE AS new_removals
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.retire_reconciliation_removed_nominal_objects();

SELECT knowledge.refresh_reconciliation_appointments(
    ARRAY(SELECT observation_id FROM read_model.projected_nominal_decision));
