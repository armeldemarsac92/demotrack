CREATE FUNCTION ingestion.documentary_admission_proofs_match(proof_groups jsonb, input_hash bytea)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT CASE WHEN jsonb_typeof(proof_groups) = 'array' THEN
        sha256(convert_to(proof_groups::text, 'UTF8')) = input_hash
        AND jsonb_array_length(proof_groups) > 0
        AND NOT EXISTS (
            SELECT FROM jsonb_array_elements(proof_groups) AS proofs(observations)
            WHERE CASE WHEN jsonb_typeof(observations) = 'array' THEN
                jsonb_array_length(observations) = 0 OR EXISTS (
                    SELECT FROM jsonb_array_elements(observations) AS witness(observation_id)
                    WHERE observation_id::text !~ '^[1-9]' OR NOT pg_input_is_valid(observation_id::text, 'bigint')
                )
            ELSE true END
        )
    ELSE false END;
$$;

ALTER TABLE knowledge.lobbying_career_recheck
    ADD COLUMN context_event_ids uuid[] NOT NULL DEFAULT '{}',
    ADD COLUMN context_unknown boolean NOT NULL DEFAULT true;

CREATE FUNCTION knowledge.retain_lobbying_career_recheck(repair boolean, input_event_id uuid, inputs_changed boolean)
RETURNS void LANGUAGE sql VOLATILE AS $$
    INSERT INTO knowledge.lobbying_career_recheck AS pending (repair_graph, context_event_ids, context_unknown)
    VALUES (repair, array_remove(ARRAY[input_event_id], NULL), input_event_id IS NULL)
    ON CONFLICT (singleton) DO UPDATE
    SET repair_graph = pending.repair_graph OR EXCLUDED.repair_graph,
        context_event_ids = ARRAY(
            SELECT DISTINCT event_id
            FROM unnest(pending.context_event_ids || EXCLUDED.context_event_ids) AS context(event_id)
            ORDER BY event_id
        ),
        context_unknown = pending.context_unknown OR (inputs_changed AND EXCLUDED.context_unknown);
$$;

CREATE FUNCTION knowledge.documentary_nominal_admission_event(canonical uuid, former_role bigint, appointment bigint)
RETURNS uuid LANGUAGE sql STABLE STRICT AS $$
    SELECT event.event_id
    FROM knowledge.identity_candidate AS link
    CROSS JOIN LATERAL knowledge.identity_latest_transition(link.method, link.rule_version,
        link.claim_observation_id, link.decision_observation_id) AS latest
    JOIN knowledge.identity_resolution_transition AS transition ON transition.id = latest.id
    JOIN events.event_journal AS event ON event.event_id = transition.source_event_id
    WHERE (link.claimant_id, link.claim_observation_id, link.decision_observation_id) = (canonical, former_role, appointment)
      AND (link.method, link.rule_version, link.state) = ('nominal_document', 2, 'confirmed')
      AND latest.current_state = 'confirmed' AND transition.origin = 'observation_batch'
      AND (transition.proof_collection_origin IS DISTINCT FROM 'manual_import')
      AND event.event_type = 'observation_batch_accepted';
$$;

ALTER TABLE knowledge.enrichment_request
    ADD COLUMN documentary_anchor_event_id uuid REFERENCES events.event_journal (event_id),
    ADD COLUMN documentary_proof_groups jsonb,
    ADD COLUMN documentary_context_event_ids uuid[],
    ADD COLUMN documentary_context_observation_ids bigint[],
    ADD CONSTRAINT enrichment_request_documentary_proofs_check CHECK (
        (documentary_anchor_event_id IS NULL AND documentary_proof_groups IS NULL
            AND documentary_context_event_ids IS NULL AND documentary_context_observation_ids IS NULL)
        OR (documentary_anchor_event_id IS NOT NULL AND outcome IS DISTINCT FROM 'withdrawn'
            AND documentary_context_event_ids IS NOT NULL AND array_position(documentary_context_event_ids, NULL) IS NULL
            AND (cardinality(documentary_context_observation_ids) > 0) IS TRUE
            AND array_position(documentary_context_observation_ids, NULL) IS NULL
            AND ingestion.documentary_admission_proofs_match(documentary_proof_groups, documentary_input) IS TRUE)
    );

CREATE FUNCTION knowledge.clear_stale_documentary_admission() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    NEW.documentary_anchor_event_id := NULL;
    NEW.documentary_proof_groups := NULL;
    NEW.documentary_context_event_ids := NULL;
    NEW.documentary_context_observation_ids := NULL;
    RETURN NEW;
END;
$$;

CREATE TRIGGER clear_stale_documentary_admission
    BEFORE UPDATE OF input_revision, documentary_generation, documentary_input, outcome ON knowledge.enrichment_request
    FOR EACH ROW
    WHEN (OLD.documentary_anchor_event_id IS NOT NULL AND (
        (OLD.input_revision, OLD.documentary_generation, OLD.documentary_input) IS DISTINCT FROM
        (NEW.input_revision, NEW.documentary_generation, NEW.documentary_input)
        OR NEW.outcome = 'withdrawn'
    ))
    EXECUTE FUNCTION knowledge.clear_stale_documentary_admission();

CREATE TABLE ingestion.batch_documentary_admission (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    anchor_event_id uuid NOT NULL REFERENCES events.event_journal (event_id),
    input_hash bytea NOT NULL,
    proof_groups jsonb NOT NULL,
    context_event_ids uuid[] NOT NULL CHECK (array_position(context_event_ids, NULL) IS NULL),
    context_observation_ids bigint[] NOT NULL CHECK (
        cardinality(context_observation_ids) > 0 AND array_position(context_observation_ids, NULL) IS NULL
    ),
    CHECK (ingestion.documentary_admission_proofs_match(proof_groups, input_hash))
);

CREATE FUNCTION ingestion.preserve_batch_documentary_admission() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'Documentary admission evidence is append-only' USING ERRCODE = 'object_not_in_prerequisite_state';
END;
$$;

CREATE TRIGGER preserve_batch_documentary_admission
    BEFORE UPDATE OR DELETE ON ingestion.batch_documentary_admission
    FOR EACH ROW EXECUTE FUNCTION ingestion.preserve_batch_documentary_admission();
