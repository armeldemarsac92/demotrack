CREATE TABLE knowledge.dated_official_position_fact (
    primary_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    supporting_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    primary_edge_id bigint NOT NULL REFERENCES knowledge.graph_edge_key (edge_id),
    supporting_edge_id bigint NOT NULL REFERENCES knowledge.graph_edge_key (edge_id),
    canonical_id uuid NOT NULL REFERENCES knowledge.identity (id),
    alias_id uuid NOT NULL REFERENCES knowledge.identity (id),
    organization_anchor_id uuid NOT NULL REFERENCES knowledge.identity (id),
    organization_alias_id uuid NOT NULL REFERENCES knowledge.identity (id),
    PRIMARY KEY (primary_observation_id, supporting_observation_id),
    CHECK (primary_observation_id <> supporting_observation_id),
    CHECK (primary_edge_id <> supporting_edge_id)
);

CREATE INDEX dated_official_position_fact_support_idx
    ON knowledge.dated_official_position_fact (supporting_observation_id);
CREATE INDEX dated_official_position_fact_primary_edge_idx
    ON knowledge.dated_official_position_fact (primary_edge_id);
CREATE INDEX dated_official_position_fact_person_idx
    ON knowledge.dated_official_position_fact (canonical_id);
CREATE INDEX dated_official_position_fact_organization_idx
    ON knowledge.dated_official_position_fact (organization_anchor_id);
CREATE INDEX dated_official_position_fact_organization_alias_idx
    ON knowledge.dated_official_position_fact (organization_alias_id);

ALTER TABLE events.reconciled_fact_transition DROP CONSTRAINT reconciled_fact_transition_fact_kind_check;
ALTER TABLE events.reconciled_fact_transition ADD CONSTRAINT reconciled_fact_transition_fact_kind_check
    CHECK (fact_kind IN ('appointment_support', 'corroborated_cabinet_period', 'dated_official_position'));

CREATE OR REPLACE FUNCTION events.reconciled_evidence_snapshot(requested_kind text, requested_fact_id bigint)
RETURNS jsonb LANGUAGE sql STABLE AS $$
    SELECT coalesce(
        CASE requested_kind
            WHEN 'appointment_support' THEN (
                SELECT jsonb_agg(jsonb_build_object(
                    'supporting_observation_id', proof.supporting_observation_id,
                    'effective_on', to_char(proof.effective_on, 'YYYY-MM-DD'),
                    'method', proof.identity_method, 'rule_version', proof.identity_rule_version
                ) ORDER BY proof.supporting_observation_id)
                FROM knowledge.position_fact_evidence AS proof
                WHERE proof.position_observation_id = requested_fact_id AND proof.kind = 'appointment'
            )
            WHEN 'corroborated_cabinet_period' THEN (
                SELECT jsonb_agg(jsonb_build_object(
                    'position_observation_id', member.position_observation_id, 'appointment_id', member.appointment_id,
                    'person_id', member.person_id, 'anchor_id', member.anchor_id
                ) ORDER BY member.position_observation_id)
                FROM read_model.cabinet_position_corroboration AS member WHERE member.fact_id = requested_fact_id
            )
            WHEN 'dated_official_position' THEN (
                SELECT jsonb_agg(jsonb_build_object('position_observation_id', member.observation_id) ORDER BY member.observation_id)
                FROM (
                    SELECT primary_observation_id AS observation_id FROM knowledge.dated_official_position_fact
                    WHERE primary_edge_id = requested_fact_id
                    UNION
                    SELECT supporting_observation_id FROM knowledge.dated_official_position_fact
                    WHERE primary_edge_id = requested_fact_id
                ) AS member
            )
        END, '[]'::jsonb);
$$;

CREATE TRIGGER capture_dated_official_position_before_write
BEFORE INSERT OR UPDATE OR DELETE ON knowledge.dated_official_position_fact FOR EACH ROW
EXECUTE FUNCTION events.track_reconciled_fact_changes('dated_official_position', 'primary_edge_id');

CREATE CONSTRAINT TRIGGER journal_dated_official_position_after_write
AFTER INSERT OR UPDATE OR DELETE ON knowledge.dated_official_position_fact DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
EXECUTE FUNCTION events.track_reconciled_fact_changes('dated_official_position', 'primary_edge_id');

-- A resolved person is a prerequisite. Reconcile only exact terms at the
-- same institution, with no conflict or disagreement on their ending.
CREATE FUNCTION knowledge.dated_official_position_pair(
    primary_observation bigint, supporting_observation bigint, canonical uuid, alias uuid)
RETURNS SETOF knowledge.dated_official_position_fact
LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    SELECT primary_observation, supporting_observation, lead.edge_id, support.edge_id,
           canonical, alias, lead.to_id, support.to_id
    FROM knowledge.official_public_affiliation_by_id(primary_observation) AS reference
    CROSS JOIN knowledge.official_public_affiliation_by_id(supporting_observation) AS mention
    JOIN ingestion.position_observation AS term ON term.observation_id = supporting_observation
    JOIN ingestion.position_observation AS official ON official.observation_id = primary_observation
    JOIN read_model.graph_edge AS lead ON lead.observation_id = primary_observation AND lead.fact_kind = 'position'
    JOIN read_model.graph_edge AS support ON support.observation_id = supporting_observation AND support.fact_kind = 'position'
    WHERE (reference.person_id, mention.person_id) = (canonical, alias)
      AND reference.elected_mandate AND mention.elected_mandate
      AND (reference.institution_key, reference.mandate_start, reference.normalized_title) =
          (mention.institution_key, mention.mandate_start, mention.normalized_title)
      AND reference.source <> mention.source AND reference.document_sha256 <> mention.document_sha256
      AND NOT read_model.identity_link_excluded(canonical, alias)
      AND NOT official.temporal_conflict AND NOT term.temporal_conflict
      AND (official.temporal_status = term.temporal_status
           OR (official.temporal_status, term.temporal_status) IN (
               ('observed_current', 'unknown'), ('unknown', 'observed_current')
           ))
      AND (official.effective_to, official.effective_to_precision) IS NOT DISTINCT FROM
          (term.effective_to, term.effective_to_precision)
      AND official.effective_to_precision IS DISTINCT FROM 'second'
      AND (lead.from_id, support.from_id, lead.relationship_type) = (canonical, alias, support.relationship_type);
$$;

CREATE FUNCTION knowledge.project_dated_official_position_fact() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    supported boolean;
BEGIN
    IF TG_OP <> 'DELETE' AND (NEW.method, NEW.rule_version, NEW.state) =
        ('official_position_affiliation', 1, 'confirmed') THEN
        IF EXISTS (
            SELECT FROM ingestion.position_observation AS term
            WHERE term.observation_id = NEW.claim_observation_id AND term.position_kind = 'elected_mandate'
        ) THEN
            WITH exact_pair AS MATERIALIZED (
                SELECT * FROM knowledge.dated_official_position_pair(
                    NEW.claim_observation_id, NEW.decision_observation_id, NEW.claimant_id, NEW.subject_id)
            ), saved AS (
                INSERT INTO knowledge.dated_official_position_fact
                SELECT * FROM exact_pair
                ON CONFLICT (primary_observation_id, supporting_observation_id) DO NOTHING
            )
            SELECT EXISTS (SELECT FROM exact_pair) INTO supported;
            IF supported THEN
                RETURN NULL;
            END IF;
        END IF;
    END IF;
    IF TG_OP <> 'INSERT' AND (OLD.method, OLD.rule_version, OLD.state) =
        ('official_position_affiliation', 1, 'confirmed') THEN
        DELETE FROM knowledge.dated_official_position_fact
        WHERE (primary_observation_id, supporting_observation_id) =
            (OLD.claim_observation_id, OLD.decision_observation_id);
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER project_dated_official_position_fact
AFTER INSERT OR UPDATE OF state OR DELETE ON knowledge.identity_candidate FOR EACH ROW
EXECUTE FUNCTION knowledge.project_dated_official_position_fact();

CREATE FUNCTION knowledge.rebuild_dated_official_position_facts(
    requested_batch uuid, left_person uuid DEFAULT NULL, right_person uuid DEFAULT NULL)
RETURNS void LANGUAGE sql SET jit = off AS $$
    WITH expected AS MATERIALIZED (
        SELECT pair.*
        FROM knowledge.identity_candidate AS decision
        JOIN ingestion.position_observation AS term ON term.observation_id = decision.claim_observation_id
        JOIN ingestion.position_observation AS supporting ON supporting.observation_id = decision.decision_observation_id
        CROSS JOIN LATERAL knowledge.dated_official_position_pair(
            decision.claim_observation_id, decision.decision_observation_id, decision.claimant_id, decision.subject_id) AS pair
        WHERE decision.method = 'official_position_affiliation' AND decision.rule_version = 1 AND decision.state = 'confirmed'
          AND term.position_kind = 'elected_mandate'
          AND (requested_batch IS NULL OR requested_batch IN (term.batch_id, supporting.batch_id))
          AND (left_person IS NULL OR (decision.claimant_id, decision.subject_id) IN (
              (left_person, right_person), (right_person, left_person)
          ))
    ), removed AS (
        DELETE FROM knowledge.dated_official_position_fact AS saved
        USING ingestion.position_observation AS term, ingestion.position_observation AS supporting
        WHERE (term.observation_id, supporting.observation_id) =
            (saved.primary_observation_id, saved.supporting_observation_id)
          AND (requested_batch IS NULL OR EXISTS (
              SELECT FROM ingestion.batch AS requested
              JOIN ingestion.batch AS edition ON (edition.source, edition.publication_scope) =
                  (requested.source, requested.publication_scope)
              WHERE requested.id = requested_batch AND edition.id IN (term.batch_id, supporting.batch_id)
          ))
          AND (left_person IS NULL OR (saved.canonical_id, saved.alias_id) IN (
              (left_person, right_person), (right_person, left_person)
          ))
          AND NOT EXISTS (
              SELECT FROM expected AS pair
              WHERE (pair.primary_observation_id, pair.supporting_observation_id) =
                  (saved.primary_observation_id, saved.supporting_observation_id)
          )
    )
    INSERT INTO knowledge.dated_official_position_fact AS saved
    SELECT * FROM expected
    ON CONFLICT (primary_observation_id, supporting_observation_id) DO UPDATE SET
        primary_edge_id = EXCLUDED.primary_edge_id, supporting_edge_id = EXCLUDED.supporting_edge_id,
        canonical_id = EXCLUDED.canonical_id, alias_id = EXCLUDED.alias_id,
        organization_anchor_id = EXCLUDED.organization_anchor_id, organization_alias_id = EXCLUDED.organization_alias_id
    WHERE (saved.primary_edge_id, saved.supporting_edge_id, saved.canonical_id, saved.alias_id,
           saved.organization_anchor_id, saved.organization_alias_id) IS DISTINCT FROM
          (EXCLUDED.primary_edge_id, EXCLUDED.supporting_edge_id, EXCLUDED.canonical_id, EXCLUDED.alias_id,
           EXCLUDED.organization_anchor_id, EXCLUDED.organization_alias_id);
$$;

CREATE FUNCTION knowledge.recheck_dated_official_position_exclusion() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    left_person uuid;
    right_person uuid;
BEGIN
    SELECT person.id INTO left_person FROM knowledge.identity AS person
    WHERE (person.source, person.kind, person.source_entity_id) = (NEW.left_source, 'person', NEW.left_id);
    SELECT person.id INTO right_person FROM knowledge.identity AS person
    WHERE (person.source, person.kind, person.source_entity_id) = (NEW.right_source, 'person', NEW.right_id);
    IF left_person IS NOT NULL AND right_person IS NOT NULL THEN
        PERFORM pg_advisory_xact_lock(501794120947239668);
        PERFORM knowledge.rebuild_dated_official_position_facts(NULL, left_person, right_person);
    END IF;
    RETURN NULL;
END;
$$;

CREATE TRIGGER recheck_dated_official_position_exclusion
AFTER INSERT OR UPDATE OF restored_at ON knowledge.identity_exclusion FOR EACH ROW
EXECUTE FUNCTION knowledge.recheck_dated_official_position_exclusion();

SELECT knowledge.rebuild_dated_official_position_facts(NULL);

-- Recheck publication for the stored pair only. A withdrawal can arrive
-- before the affected decision is reprojected.
CREATE VIEW read_model.current_dated_official_position_fact AS
SELECT pair.* FROM knowledge.dated_official_position_fact AS pair
JOIN read_model.graph_edge AS lead ON (lead.edge_id, lead.observation_id) = (pair.primary_edge_id, pair.primary_observation_id)
JOIN read_model.graph_edge AS support ON (support.edge_id, support.observation_id) = (pair.supporting_edge_id, pair.supporting_observation_id)
WHERE EXISTS (
    SELECT FROM read_model.visible_identity_links_for_pair(pair.canonical_id, pair.alias_id) AS proof
    WHERE (proof.claim_observation_id, proof.decision_observation_id, proof.method) =
        (pair.primary_observation_id, pair.supporting_observation_id, 'official_position_affiliation')
)
  AND read_model.ordinary_graph_edge_is_public(lead)
  AND read_model.ordinary_graph_edge_is_public(support)
  AND read_model.identity_link_allows_publication(pair.canonical_id, pair.alias_id)
  AND NOT EXISTS (
      SELECT FROM knowledge.dated_official_position_fact AS competing
      WHERE competing.supporting_observation_id = pair.supporting_observation_id
        AND competing.primary_edge_id <> pair.primary_edge_id
  );

CREATE FUNCTION read_model.current_position_corroboration(position_id bigint, position_kind text)
RETURNS TABLE (fact_id bigint, evidence_observation_id bigint, representative_observation_id bigint)
LANGUAGE plpgsql STABLE STRICT ROWS 2 SET jit = off AS $$
BEGIN
    IF position_kind = 'ministerial_cabinet' THEN
        RETURN QUERY SELECT * FROM read_model.current_cabinet_position_corroboration(position_id);
    ELSIF position_kind = 'elected_mandate' THEN
        RETURN QUERY
        WITH requested AS MATERIALIZED (
            SELECT current.primary_observation_id, current.primary_edge_id
            FROM read_model.current_dated_official_position_fact AS current
            WHERE position_id IN (current.primary_observation_id, current.supporting_observation_id)
        )
        SELECT request.primary_edge_id, request.primary_observation_id, request.primary_observation_id
        FROM requested AS request
        UNION
        SELECT request.primary_edge_id, current.supporting_observation_id, request.primary_observation_id
        FROM requested AS request
        JOIN read_model.current_dated_official_position_fact AS current USING (primary_observation_id);
    END IF;
END;
$$;

CREATE OR REPLACE VIEW read_model.consolidated_graph_position AS
SELECT pair.primary_edge_id, pair.supporting_edge_id, pair.canonical_id,
       pair.organization_anchor_id, pair.organization_alias_id, false AS organization_position_only
FROM read_model.documented_graph_position_pair AS pair
WHERE pair.organization_alias_id = pair.organization_anchor_id
   OR NOT EXISTS (
       SELECT FROM knowledge.graph_documentary_position_pair AS alternative
       WHERE alternative.organization_alias_id = pair.organization_alias_id
         AND alternative.organization_anchor_id <> pair.organization_anchor_id
   )
   OR read_model.documented_graph_organization_anchor(pair.organization_alias_id) = pair.organization_anchor_id
UNION ALL
SELECT pair.primary_edge_id, pair.supporting_edge_id, pair.canonical_id,
       pair.organization_anchor_id, pair.organization_alias_id, true
FROM read_model.current_dated_official_position_fact AS pair;

CREATE OR REPLACE FUNCTION read_model.graph_documentary_positions(node_id uuid, node_kind text)
RETURNS SETOF read_model.consolidated_graph_position
LANGUAGE plpgsql STABLE STRICT ROWS 4 SET jit = off AS $$
BEGIN
    IF node_kind = 'person' THEN
        RETURN QUERY SELECT pair.* FROM read_model.consolidated_graph_position AS pair WHERE pair.canonical_id = node_id;
    ELSIF node_kind = 'organization' THEN
        RETURN QUERY
        SELECT pair.* FROM read_model.consolidated_graph_position AS pair
        WHERE pair.organization_anchor_id = node_id
           OR (pair.organization_position_only AND pair.organization_alias_id = node_id);
    END IF;
END;
$$;
