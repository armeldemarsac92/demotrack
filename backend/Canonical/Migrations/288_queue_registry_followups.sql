CREATE TABLE knowledge.registry_followup (
    kind text PRIMARY KEY CHECK (kind IN ('directory', 'careers')),
    event_id uuid NOT NULL REFERENCES events.event_journal (event_id),
    other_inputs_changed boolean NOT NULL DEFAULT false,
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts BETWEEN 0 AND 3),
    next_attempt_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    failed_at timestamptz,
    CHECK ((failed_at IS NOT NULL) = (attempts = 3))
);

ALTER TABLE knowledge.identity_resolution_transition
    DROP CONSTRAINT identity_resolution_transition_origin_check,
    ADD CONSTRAINT identity_resolution_transition_origin_check CHECK (origin IN (
        'observation_batch', 'batch_rebuild', 'withdrawal', 'startup_recheck', 'deferred_recheck',
        'rebuild_repair', 'identity_exclusion', 'manual_proof_publication'
    ));

ALTER TABLE events.reconciled_fact_transition
    DROP CONSTRAINT reconciled_fact_transition_origin_check,
    ADD CONSTRAINT reconciled_fact_transition_origin_check CHECK (origin IN (
        'observation_batch', 'batch_rebuild', 'withdrawal', 'startup_recheck', 'deferred_recheck', 'rebuild_repair',
        'identity_exclusion', 'database_reconciliation', 'manual_proof_publication'
    ));

DO $$
DECLARE
    original text := pg_get_viewdef('knowledge.identity_first_confirmation_provenance'::regclass);
    updated text;
BEGIN
    updated := replace(original, '''startup_recheck''::text', '''startup_recheck''::text, ''deferred_recheck''::text');
    IF updated = original THEN
        RAISE EXCEPTION 'Missing first confirmation reassessment origins';
    END IF;
    EXECUTE 'CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_provenance AS ' || updated;
END;
$$;

-- A current document can still support an affiliation whose competitor has
-- yet to be reconciled. Use roster membership only to hold possible aliases,
-- including aliases whose other source observations use a different spelling.
CREATE FUNCTION knowledge.official_affiliation_waits_for_registry(requested_alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.registry_followup AS pending
        JOIN events.event_journal AS event ON event.event_id = pending.event_id
        JOIN knowledge.identity_evidence AS binding ON binding.entity_id = requested_alias
        JOIN ingestion.person_observation AS observed ON observed.observation_id = binding.observation_id
        JOIN read_model.projected_identity AS roster ON roster.normalized_name = observed.normalized_name
            AND (roster.source, roster.revision, roster.kind) = ('lobbying', event.revision, 'person')
        WHERE pending.kind = 'careers' AND observed.normalized_name <> ''
    );
$$;

-- The public overload can hold a link while competition and exclusion checks
-- still see its underlying proof through the registered adapters.
CREATE OR REPLACE FUNCTION read_model.visible_identity_links_for_pair(canonical uuid, alias uuid)
RETURNS SETOF read_model.visible_identity_link LANGUAGE sql STABLE STRICT AS $$
    SELECT proof.* FROM read_model.visible_identity_links_for_pair(canonical, alias, false) AS proof
    WHERE proof.method <> 'official_position_affiliation'
       OR NOT knowledge.official_affiliation_waits_for_registry(alias);
$$;

CREATE OR REPLACE VIEW read_model.current_dated_official_position_fact AS
SELECT pair.*
FROM knowledge.dated_official_position_fact AS pair
WHERE read_model.dated_position_fact_is_public(pair)
  AND (NOT knowledge.official_affiliation_waits_for_registry(pair.alias_id)
       OR read_model.dated_position_has_independent_identity(pair.canonical_id, pair.alias_id))
  AND NOT EXISTS (
      SELECT FROM knowledge.dated_official_position_fact AS competing
      WHERE competing.supporting_observation_id = pair.supporting_observation_id
        AND competing.primary_edge_id <> pair.primary_edge_id
        AND (read_model.dated_position_fact_is_public(competing)
             OR read_model.dated_position_fact_waits_for_projection(competing))
  );
