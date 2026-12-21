ALTER TABLE knowledge.identity_exclusion ADD COLUMN IF NOT EXISTS reason text;
ALTER TABLE knowledge.identity_exclusion ADD COLUMN IF NOT EXISTS restoration_reason text;
ALTER TABLE knowledge.identity_exclusion ADD COLUMN IF NOT EXISTS review_id uuid;
ALTER TABLE knowledge.identity_exclusion ADD COLUMN IF NOT EXISTS review_key text;

CREATE TABLE knowledge.identity_reconciliation_run (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    started_at timestamptz NOT NULL DEFAULT transaction_timestamp(),
    completed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    scheduled boolean NOT NULL,
    changed boolean NOT NULL,
    provider_sources integer NOT NULL,
    offices integer NOT NULL,
    holder_names integer NOT NULL
);

CREATE TABLE knowledge.identity_audit_cursor (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    last_id uuid,
    last_bucket bigint,
    inputs bigint,
    started_at timestamptz NOT NULL DEFAULT '-infinity',
    CHECK ((last_bucket IS NULL) = (last_id IS NULL))
);
INSERT INTO knowledge.identity_audit_cursor DEFAULT VALUES;

CREATE TABLE knowledge.identity_candidate_review (
    entity_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    observation_id bigint REFERENCES ingestion.observation (id),
    outcome text NOT NULL CHECK (outcome IN ('waiting', 'candidate', 'overflow', 'inactive')),
    candidates jsonb NOT NULL,
    checked_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- A restored or revoked member can affect every proof using the same anchor.
-- These are dependencies to recheck, never an assertion of public identity.
ALTER VIEW knowledge.changed_person_link RENAME TO changed_person_evidence;
CREATE VIEW knowledge.changed_person_link AS
WITH RECURSIVE reviewed(entity_id) AS (
    SELECT i.id FROM knowledge.identity_exclusion exclusion
    CROSS JOIN LATERAL (VALUES (exclusion.left_source, exclusion.left_id), (exclusion.right_source, exclusion.right_id)) endpoint(source, key)
    JOIN knowledge.identity i ON (i.source, i.kind, i.source_entity_id) = (endpoint.source, 'person', endpoint.key)
    WHERE exclusion.changed_in = pg_current_xact_id_if_assigned()
    UNION
    SELECT neighbor.id FROM reviewed member
    CROSS JOIN LATERAL (
        SELECT p.canonical_id AS id FROM knowledge.public_link_candidate p WHERE p.alias_id = member.entity_id
        UNION ALL
        SELECT p.alias_id FROM knowledge.public_link_candidate p WHERE p.canonical_id = member.entity_id
    ) neighbor
)
SELECT entity_id, method FROM knowledge.changed_person_evidence
UNION ALL SELECT entity_id, 'identity_exclusion' FROM reviewed;

ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN IF NOT EXISTS source_event_id uuid REFERENCES events.event_journal (event_id)
        DEFAULT nullif(current_setting('demotrack.projection_event_id', true), '')::uuid;

-- This immutable record covers rules whose detailed transition history was
-- previously missing. The existing transition and witness tables remain intact.
CREATE TABLE knowledge.identity_first_proof (
    method text NOT NULL, rule_version integer NOT NULL,
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    subject_id uuid NOT NULL REFERENCES knowledge.identity (id),
    claim_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    decision_observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    reference_id text,
    recorded_at timestamptz NOT NULL,
    origin text,
    transition_id bigint REFERENCES knowledge.identity_resolution_transition (id),
    source_event_id uuid REFERENCES events.event_journal (event_id),
    PRIMARY KEY (method, claimant_id, subject_id)
);

INSERT INTO knowledge.identity_first_proof (
    method, rule_version, claimant_id, subject_id, claim_observation_id,
    decision_observation_id, recorded_at, origin, transition_id, source_event_id)
SELECT DISTINCT ON (c.method, c.claimant_id, c.subject_id)
    c.method, t.rule_version, c.claimant_id, c.subject_id, t.claim_observation_id,
    t.decision_observation_id, t.occurred_at, t.origin, t.id, t.source_event_id
FROM knowledge.identity_resolution_transition t
JOIN knowledge.identity_candidate c USING (method, rule_version, claim_observation_id, decision_observation_id)
WHERE t.current_state = 'confirmed'
ORDER BY c.method, c.claimant_id, c.subject_id, t.id;

-- When no historical transition exists, only a surviving confirmation is known.
-- Its timestamp is the migration's observation, not an asserted first decision.
INSERT INTO knowledge.identity_first_proof (
    method, rule_version, claimant_id, subject_id, claim_observation_id,
    decision_observation_id, reference_id, recorded_at, origin)
SELECT DISTINCT ON (method, claimant_id, subject_id)
    method, rule_version, claimant_id, subject_id, claim_observation_id,
    decision_observation_id, reference_id, clock_timestamp(), 'migration_existing_candidate'
FROM knowledge.identity_candidate WHERE state = 'confirmed'
ORDER BY method, claimant_id, subject_id, evaluated_at, claim_observation_id, decision_observation_id
ON CONFLICT DO NOTHING;

CREATE FUNCTION knowledge.record_identity_first_proof() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    proof record;
BEGIN
    -- A decision and its transition can be written by the same SQL statement.
    -- Prefer that evidence to the context used by rules without a transition.
    SELECT id, occurred_at, origin, source_event_id INTO proof
    FROM knowledge.identity_resolution_transition
    WHERE (method, rule_version, claim_observation_id, decision_observation_id) =
          (NEW.method, NEW.rule_version, NEW.claim_observation_id, NEW.decision_observation_id)
      AND current_state = 'confirmed'
    ORDER BY id LIMIT 1;

    INSERT INTO knowledge.identity_first_proof (
        method, rule_version, claimant_id, subject_id, claim_observation_id,
        decision_observation_id, reference_id, recorded_at, origin, transition_id, source_event_id)
    VALUES (NEW.method, NEW.rule_version, NEW.claimant_id, NEW.subject_id, NEW.claim_observation_id,
        NEW.decision_observation_id, NEW.reference_id, coalesce(proof.occurred_at, clock_timestamp()),
        coalesce(proof.origin, nullif(current_setting('demotrack.fact_origin', true), '')), proof.id,
        coalesce(proof.source_event_id, nullif(current_setting('demotrack.projection_event_id', true), '')::uuid))
    ON CONFLICT DO NOTHING;
    RETURN NULL;
END;
$$;
CREATE TRIGGER record_identity_first_proof
AFTER INSERT OR UPDATE OF state ON knowledge.identity_candidate
FOR EACH ROW WHEN (NEW.state = 'confirmed')
EXECUTE FUNCTION knowledge.record_identity_first_proof();

-- Search's candidate shortcut must also respect the same publication veto.
DO $$
BEGIN
    EXECUTE 'CREATE VIEW read_model.unfiltered_search_alias AS ' ||
        pg_get_viewdef('read_model.search_alias'::regclass);
END;
$$;
CREATE OR REPLACE VIEW read_model.search_alias AS
SELECT * FROM read_model.unfiltered_search_alias
WHERE NOT read_model.identity_link_excluded(canonical_id, alias_id);

-- V already filters electoral mandates through its publication index.
-- A newly collected signed appointment or career has no entry in that
-- historical index. Apply the upstream veto at the common proof read,
-- including the holders of the signed act and the former mandate.
DO $archive$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN
        RETURN;
    END IF;
    CREATE FUNCTION read_model.independent_identity_excluded(canonical uuid, alias uuid)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $veto$
        SELECT read_model.identity_link_excluded(canonical, alias, ARRAY['named_document_citation', 'mandate_summary']);
    $veto$;
    EXECUTE format($mandates$
        CREATE OR REPLACE VIEW read_model.mandate_identity AS
        SELECT * FROM (%s) proof
        WHERE NOT read_model.independent_identity_excluded(proof.claimant_id, proof.subject_id)
    $mandates$, rtrim(pg_get_viewdef('read_model.mandate_identity'::regclass), E'; \n'));

    EXECUTE format($careers$
        CREATE OR REPLACE VIEW knowledge.current_career_support AS
        SELECT proof.* FROM (%s) proof
        WHERE NOT read_model.independent_identity_excluded(proof.canonical_id, proof.alias_id)
          AND NOT EXISTS (
              SELECT FROM knowledge.position appointment, knowledge.position former
              WHERE (appointment.observation_id, former.observation_id) = (proof.appointment, proof.former)
                AND read_model.independent_identity_excluded(appointment.person_id, former.person_id)
          )
    $careers$, rtrim(pg_get_viewdef('knowledge.current_career_support'::regclass), E'; \n'));
END;
$archive$;

-- Evidence can change without delivery of another batch, for example
-- when the veto on a supporting appointment is lifted. Both paths use
-- the same proposals and preserve the reason for the transition.
CREATE FUNCTION knowledge.recheck_registry_careers(reason text) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    rule constant text := 'signed_mandate_employment';
BEGIN
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF NOT EXISTS (SELECT FROM knowledge.identity_candidate WHERE method = rule AND state <> 'superseded')
       AND NOT EXISTS (SELECT FROM knowledge.identity_candidate
                       WHERE method IN ('dated_mandate', 'nominal_document') AND state = 'confirmed') THEN RETURN; END IF;

    WITH witnesses AS MATERIALIZED (
        SELECT r AS evidence, r.anchor, r.actor, r.siren, endpoint.*
        FROM knowledge.registry_career_input AS r
        CROSS JOIN LATERAL (
            SELECT r.representative AS alias, r.representative_proof AS person
            UNION ALL SELECT r.witness, r.witness_proof WHERE r.anchor <> r.witness
        ) AS endpoint
    ), proposals AS (
        SELECT anchor, actor, alias, person, 'siren:' || min(siren) AS reference_id,
               sha256(convert_to(jsonb_agg(DISTINCT to_jsonb(evidence) ORDER BY to_jsonb(evidence))::text, 'UTF8')) AS fingerprint,
               NULL::text AS scope, count(DISTINCT siren) = 1 AS valid
        FROM witnesses w GROUP BY anchor, actor, alias, person
    )
    INSERT INTO knowledge.career_support(transition_id, evidence)
    SELECT t.transition_id, w.evidence
    FROM knowledge.record_career_changes(rule, ARRAY(SELECT ROW(p.*)::knowledge.career_pair FROM proposals p), reason) AS t
    JOIN witnesses w ON (t.actor_id, t.person_id) = (w.actor, w.person);
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.reconcile_mandates(changed_batches uuid[], withdrawal_kind text DEFAULT NULL,
    withdrawn_key text DEFAULT NULL) RETURNS void LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.reconcile_dated_mandates(changed_batches, withdrawal_kind, withdrawn_key);
    IF NOT EXISTS (
        SELECT FROM ingestion.position_observation
        WHERE batch_id = ANY(changed_batches) AND position_kind IN
            ('ministerial_cabinet','professional_affiliation','institutional_relations','lobbying_representative','registered_management')
        UNION ALL
        SELECT FROM ingestion.legal_unit_observation WHERE batch_id = ANY(changed_batches)
        UNION ALL
        SELECT FROM ingestion.nominal_decision_observation WHERE batch_id = ANY(changed_batches)
            AND decision_kind = 'nomination' AND cabinet_issuer IS NOT NULL
    ) THEN RETURN; END IF;
    PERFORM knowledge.recheck_registry_careers(
        CASE WHEN withdrawal_kind IS NULL THEN 'observation_batch' ELSE 'withdrawal' END);
END;
$$;
