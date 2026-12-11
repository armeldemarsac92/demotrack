CREATE TABLE knowledge.reconciliation_candidate_evidence (
    visibility_scope text NOT NULL CHECK (visibility_scope <> ''),
    target_kind text NOT NULL CHECK (target_kind <> ''),
    block_kind text NOT NULL CHECK (block_kind <> ''),
    block_value text NOT NULL CHECK (block_value <> ''),
    representative text COLLATE "C" NOT NULL CHECK (representative <> ''),
    observation_id bigint NOT NULL REFERENCES ingestion.observation (id) ON DELETE CASCADE,
    PRIMARY KEY (visibility_scope, target_kind, block_kind, block_value, representative, observation_id)
);

CREATE INDEX reconciliation_candidate_observation_idx
    ON knowledge.reconciliation_candidate_evidence (observation_id);

CREATE TYPE knowledge.reconciliation_block_key AS (kind text, value text);

CREATE FUNCTION knowledge.reconciliation_candidates(scope text, target text,
    blocks knowledge.reconciliation_block_key[], excluded_representative text DEFAULT NULL)
RETURNS TABLE (representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE AS $$
    WITH RECURSIVE blocks_in_order AS (
        SELECT kind, value, min(priority) AS priority
        FROM unnest(blocks) WITH ORDINALITY AS requested(kind, value, priority)
        GROUP BY kind, value
    ), witnesses AS (
        SELECT block.kind, block.value, block.priority, candidate.representative, candidate.observation_id,
               (candidate.representative IS DISTINCT FROM excluded_representative)::int AS visited
        FROM blocks_in_order AS block
        CROSS JOIN LATERAL (
            SELECT evidence.representative, evidence.observation_id
            FROM knowledge.reconciliation_candidate_evidence AS evidence
            WHERE (evidence.visibility_scope, evidence.target_kind, evidence.block_kind, evidence.block_value)
                  = (scope, target, block.kind, block.value)
            ORDER BY evidence.representative, evidence.observation_id
            LIMIT 1
        ) AS candidate
        UNION ALL
        -- Seek past all attestations of the last representative instead of scanning its duplicates.
        SELECT last.kind, last.value, last.priority, candidate.representative, candidate.observation_id,
               last.visited + (candidate.representative IS DISTINCT FROM excluded_representative)::int
        FROM witnesses AS last
        CROSS JOIN LATERAL (
            SELECT evidence.representative, evidence.observation_id
            FROM knowledge.reconciliation_candidate_evidence AS evidence
            WHERE (evidence.visibility_scope, evidence.target_kind, evidence.block_kind, evidence.block_value)
                  = (scope, target, last.kind, last.value)
              AND evidence.representative > last.representative
            ORDER BY evidence.representative, evidence.observation_id
            LIMIT 1
        ) AS candidate
        WHERE last.visited < 21
    )
    SELECT hit.representative,
           (array_agg(hit.observation_id ORDER BY hit.priority, hit.observation_id))[1],
           array_agg(DISTINCT hit.kind ORDER BY hit.kind)
    FROM witnesses AS hit
    WHERE hit.representative IS DISTINCT FROM excluded_representative
    GROUP BY hit.representative
    ORDER BY min(hit.priority), hit.representative
    LIMIT 21;
$$;

-- Adapt the existing public nominal proof contract. The date and reference
-- keys propose candidates; the documented proof still decides a match.
CREATE FUNCTION knowledge.refresh_reconciliation_appointments(affected_observations bigint[])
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
                decision.text_id <> '')
    ) AS block(kind, value, present)
    WHERE decision.observation_id = ANY(affected_observations)
      AND decision.decision_kind = 'nomination' AND block.present
    ON CONFLICT DO NOTHING;

    GET DIAGNOSTICS written = ROW_COUNT;
    RETURN written;
END;
$$;

CREATE FUNCTION knowledge.remove_projected_appointment_index() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    DELETE FROM knowledge.reconciliation_candidate_evidence AS entry
    USING retired_decisions AS retired
    WHERE entry.visibility_scope = 'public' AND entry.target_kind = 'appointment'
      AND entry.observation_id = retired.observation_id;
    RETURN NULL;
END;
$$;

CREATE TRIGGER remove_projected_appointment_index
AFTER DELETE ON read_model.projected_nominal_decision
REFERENCING OLD TABLE AS retired_decisions
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.remove_projected_appointment_index();

SELECT knowledge.refresh_reconciliation_appointments(
    ARRAY(SELECT observation_id FROM read_model.projected_nominal_decision));
