CREATE TABLE read_model.cabinet_position_corroboration (
    position_observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation (observation_id),
    fact_id bigint NOT NULL REFERENCES knowledge.graph_edge_key (edge_id),
    person_id uuid NOT NULL REFERENCES knowledge.identity (id),
    anchor_id uuid NOT NULL REFERENCES knowledge.identity (id),
    appointment_id bigint NOT NULL REFERENCES ingestion.nominal_decision_observation (observation_id)
);

CREATE INDEX cabinet_position_corroboration_fact_idx ON read_model.cabinet_position_corroboration (fact_id, position_observation_id);
CREATE INDEX cabinet_position_corroboration_person_idx ON read_model.cabinet_position_corroboration (person_id, anchor_id);
CREATE INDEX cabinet_position_corroboration_anchor_idx ON read_model.cabinet_position_corroboration (anchor_id);

CREATE TABLE knowledge.cabinet_position_corroboration_recheck (
    person_id uuid PRIMARY KEY REFERENCES knowledge.identity (id)
);

-- Nominal arbitration can affect an existing opinion when a competing claim
-- from a different person or collection changes. Take the affected people from
-- the fact evidence that arbitration actually added, changed or withdrew.
CREATE FUNCTION knowledge.queue_cabinet_position_corroboration() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    INSERT INTO knowledge.cabinet_position_corroboration_recheck (person_id)
    SELECT DISTINCT position.person_id
    FROM changed_position_evidence AS change
    JOIN knowledge.position AS position ON position.observation_id = change.position_observation_id
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
    WHERE batch.source = 'hatvp-mobility-opinions' AND detail.position_kind = 'ministerial_cabinet'
    ON CONFLICT DO NOTHING;
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_cabinet_position_corroboration_insert AFTER INSERT ON knowledge.position_fact_evidence
REFERENCING NEW TABLE AS changed_position_evidence FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_cabinet_position_corroboration();
CREATE TRIGGER queue_cabinet_position_corroboration_update AFTER UPDATE ON knowledge.position_fact_evidence
REFERENCING NEW TABLE AS changed_position_evidence FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_cabinet_position_corroboration();
CREATE TRIGGER queue_cabinet_position_corroboration_delete AFTER DELETE ON knowledge.position_fact_evidence
REFERENCING OLD TABLE AS changed_position_evidence FOR EACH STATEMENT EXECUTE FUNCTION knowledge.queue_cabinet_position_corroboration();

-- Identity resolution supplies the person. An independent signed act and the
-- exact dates supplied by the opinions identify the shared appointment period.
CREATE FUNCTION knowledge.refresh_cabinet_position_corroboration(opinion_scope text DEFAULT NULL, pending_only boolean DEFAULT false)
RETURNS void LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    member_id uuid;
    pending_people uuid[];
    affected_anchors uuid[];
    affected_people uuid[];
BEGIN
    WITH pending AS (DELETE FROM knowledge.cabinet_position_corroboration_recheck RETURNING person_id)
    SELECT ARRAY(SELECT person_id FROM pending) INTO pending_people;

    IF opinion_scope IS NOT NULL THEN
        SELECT identity.id INTO member_id
        FROM knowledge.identity AS identity
        WHERE (identity.source, identity.kind, identity.source_entity_id) =
            ('hatvp-mobility-opinions', 'person', 'hatvp-mobility-opinions:' || opinion_scope || ':subject');
    END IF;

    IF opinion_scope IS NOT NULL OR pending_only THEN
        IF member_id IS NULL AND cardinality(pending_people) = 0 THEN
            RETURN;
        END IF;

        WITH members AS (SELECT unnest(pending_people) AS id UNION SELECT member_id WHERE member_id IS NOT NULL)
        SELECT ARRAY(
            SELECT id FROM members
            UNION SELECT read_model.identity_anchor(id) FROM members
            UNION SELECT previous.anchor_id FROM members JOIN read_model.cabinet_position_corroboration AS previous ON previous.person_id = members.id
        ) INTO affected_anchors;
        SELECT ARRAY(
            SELECT unnest(affected_anchors)
            UNION SELECT alias_id FROM knowledge.identity_publication_link WHERE canonical_id = ANY(affected_anchors)
            UNION SELECT person_id FROM read_model.cabinet_position_corroboration WHERE anchor_id = ANY(affected_anchors)
        ) INTO affected_people;
    END IF;

    CREATE TEMP TABLE staged_cabinet_position_corroboration ON COMMIT DROP AS
    WITH inputs AS MATERIALIZED (
        SELECT DISTINCT position.observation_id, position.person_id, batch.publication_scope,
               detail.effective_from, detail.effective_to, read_model.identity_anchor(position.person_id) AS anchor_id
        FROM knowledge.position_fact_evidence AS facts
        JOIN read_model.projected_position AS position ON position.observation_id = facts.position_observation_id
        JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        WHERE facts.kind = 'appointment' AND position.source = 'hatvp-mobility-opinions'
          AND detail.position_kind = 'ministerial_cabinet' AND detail.temporal_status = 'ended' AND NOT detail.temporal_conflict
          AND detail.effective_from_precision = 'day' AND detail.effective_to_precision = 'day'
          AND detail.effective_from < detail.effective_to
          AND (affected_people IS NULL OR position.person_id = ANY(affected_people))
    ), possible_groups AS MATERIALIZED (
        SELECT anchor_id, effective_from, effective_to
        FROM inputs GROUP BY anchor_id, effective_from, effective_to
        HAVING count(DISTINCT publication_scope) > 1
    ), signed AS MATERIALIZED (
        SELECT inputs.*, support.appointment_id
        FROM inputs JOIN possible_groups USING (anchor_id, effective_from, effective_to)
        CROSS JOIN LATERAL (
            SELECT min(current.supporting_observation_id) AS appointment_id
            FROM read_model.signed_cabinet_appointment_fact_at(inputs.observation_id) AS current
            WHERE current.effective_on = inputs.effective_from
            HAVING count(DISTINCT current.supporting_observation_id) = 1
        ) AS support
        WHERE affected_anchors IS NULL OR inputs.anchor_id = ANY(affected_anchors)
    ), groups AS (
        SELECT anchor_id, appointment_id, effective_from, effective_to
        FROM signed GROUP BY anchor_id, appointment_id, effective_from, effective_to
        HAVING count(DISTINCT publication_scope) > 1
    ), representatives AS (
        SELECT DISTINCT ON (anchor_id, appointment_id, effective_from, effective_to)
               anchor_id, appointment_id, effective_from, effective_to, signed.observation_id
        FROM signed JOIN groups USING (anchor_id, appointment_id, effective_from, effective_to)
        ORDER BY anchor_id, appointment_id, effective_from, effective_to,
                 (signed.person_id = signed.anchor_id) DESC, signed.observation_id
    )
    SELECT signed.observation_id, edge.fact_id, signed.person_id, signed.anchor_id, signed.appointment_id
    FROM signed JOIN representatives USING (anchor_id, appointment_id, effective_from, effective_to)
    -- Reuse the representative's ordinary fact ID so its source position
    -- keeps its identifier when corroboration becomes unavailable.
    JOIN LATERAL (
        SELECT min(graph.edge_id) AS fact_id FROM read_model.graph_edge AS graph
        WHERE graph.observation_id = representatives.observation_id AND graph.fact_kind = 'position'
          AND read_model.ordinary_graph_edge_is_public(graph)
    ) AS edge ON edge.fact_id IS NOT NULL;

    DELETE FROM read_model.cabinet_position_corroboration AS old
    WHERE (affected_anchors IS NULL OR old.anchor_id = ANY(affected_anchors))
      AND NOT EXISTS (
          SELECT FROM staged_cabinet_position_corroboration AS staged
          WHERE staged.observation_id = old.position_observation_id
      );

    INSERT INTO read_model.cabinet_position_corroboration AS saved
        (position_observation_id, fact_id, person_id, anchor_id, appointment_id)
    SELECT observation_id, fact_id, person_id, anchor_id, appointment_id
    FROM staged_cabinet_position_corroboration
    ON CONFLICT (position_observation_id) DO UPDATE SET
        fact_id = EXCLUDED.fact_id, person_id = EXCLUDED.person_id, anchor_id = EXCLUDED.anchor_id, appointment_id = EXCLUDED.appointment_id
    WHERE (saved.fact_id, saved.person_id, saved.anchor_id, saved.appointment_id) IS DISTINCT FROM
          (EXCLUDED.fact_id, EXCLUDED.person_id, EXCLUDED.anchor_id, EXCLUDED.appointment_id);

    DROP TABLE staged_cabinet_position_corroboration;
END;
$$;

-- Only inspect the members of the stored group. Publication checks can hide
-- one piece before the next projection and leave the other visible as a fact.
CREATE FUNCTION read_model.current_cabinet_position_corroboration(position_id bigint)
RETURNS TABLE (fact_id bigint, evidence_observation_id bigint, representative_observation_id bigint)
LANGUAGE sql STABLE STRICT ROWS 2 SET jit = off AS $$
    WITH current_members AS MATERIALIZED (
        SELECT member.fact_id, member.position_observation_id, member.person_id = member.anchor_id AS anchor_position,
               batch.publication_scope
        FROM read_model.cabinet_position_corroboration AS requested
        JOIN read_model.cabinet_position_corroboration AS member USING (fact_id)
        JOIN ingestion.position_observation AS detail ON detail.observation_id = member.position_observation_id
        JOIN ingestion.batch AS batch ON batch.id = detail.batch_id
        WHERE requested.position_observation_id = position_id AND member.anchor_id = read_model.identity_anchor(member.person_id)
          AND EXISTS (
              SELECT FROM read_model.signed_cabinet_appointment_fact_at(member.position_observation_id) AS support
              WHERE support.supporting_observation_id = member.appointment_id
          )
    )
    SELECT member.fact_id, member.position_observation_id,
           first_value(member.position_observation_id) OVER (ORDER BY member.anchor_position DESC, member.position_observation_id)
    FROM current_members AS member
    WHERE EXISTS (SELECT FROM current_members AS requested WHERE requested.position_observation_id = position_id)
      AND (SELECT count(DISTINCT publication_scope) FROM current_members) > 1;
$$;

INSERT INTO knowledge.identity_proof_recheck (requested) VALUES (true) ON CONFLICT DO NOTHING;
