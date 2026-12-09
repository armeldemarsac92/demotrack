-- Keep the same lock order as the identity projector during the upgrade.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

ALTER TABLE knowledge.identity_publication_proof_adapter
    ADD COLUMN members_view regclass,
    ADD COLUMN member_history_view regclass,
    ADD CHECK ((members_view IS NULL) = (member_history_view IS NULL));

ALTER VIEW knowledge.identity_publication_companion_history RENAME TO government_identity_companion_history;

UPDATE knowledge.identity_publication_proof_adapter
SET members_view = 'knowledge.government_identity_member'::regclass,
    member_history_view = 'knowledge.government_identity_companion_history'::regclass
WHERE method = 'government_appointment';

-- A rule may publish both endpoints of a direct decision or the members
-- attested by its proof. The projector reconciles the requested aliases either way.
CREATE FUNCTION knowledge.identity_publication_inputs(aliases uuid[])
RETURNS TABLE (canonical_id uuid, alias_id uuid, method text)
LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    adapter record;
BEGIN
    RETURN QUERY
    SELECT decision.claimant_id, decision.subject_id, decision.method
    FROM knowledge.identity_candidate AS decision
    JOIN knowledge.identity_publication_proof_adapter AS registered
      ON (registered.method, registered.direct_rule_version) = (decision.method, decision.rule_version)
    WHERE decision.state = 'confirmed' AND decision.subject_id = ANY(aliases);

    FOR adapter IN
        SELECT registered.method, registered.members_view
        FROM knowledge.identity_publication_proof_adapter AS registered
        WHERE registered.members_view IS NOT NULL
    LOOP
        RETURN QUERY EXECUTE format(
            'SELECT member.canonical_id, member.alias_id, $1 FROM %s AS member WHERE member.alias_id = ANY($2)',
            adapter.members_view
        ) USING adapter.method, aliases;
    END LOOP;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_identity_publication(aliases uuid[])
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    previous_anchors uuid[];
BEGIN
    IF cardinality(aliases) = 0 THEN
        RETURN;
    END IF;

    -- Reconcile the entire support set of each affected alias before
    -- rechecking paths that can now have a different anchor or cycle.
    PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));
    SELECT ARRAY(
        SELECT DISTINCT canonical_id FROM knowledge.identity_publication_link WHERE alias_id = ANY(aliases)
    ) INTO previous_anchors;

    DELETE FROM knowledge.identity_publication_link AS published
    WHERE published.alias_id = ANY(aliases) AND NOT EXISTS (
        SELECT FROM knowledge.identity_publication_inputs(aliases) AS support
        WHERE (support.alias_id, support.canonical_id, support.method) =
              (published.alias_id, published.canonical_id, published.method)
    );

    INSERT INTO knowledge.identity_publication_link (alias_id, canonical_id, method)
    SELECT DISTINCT alias_id, canonical_id, method FROM knowledge.identity_publication_inputs(aliases)
    ON CONFLICT DO NOTHING;

    DELETE FROM knowledge.identity_publication_anchor AS published
    WHERE published.alias_id = ANY(aliases) AND NOT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS edge WHERE edge.alias_id = published.alias_id
    );

    INSERT INTO knowledge.identity_publication_anchor AS published (alias_id, canonical_id)
    SELECT alias_id, CASE WHEN count(DISTINCT canonical_id) = 1 THEN (array_agg(canonical_id))[1] END
    FROM knowledge.identity_publication_link WHERE alias_id = ANY(aliases)
    GROUP BY alias_id
    ON CONFLICT (alias_id) DO UPDATE SET canonical_id = EXCLUDED.canonical_id
    WHERE published.canonical_id IS DISTINCT FROM EXCLUDED.canonical_id;

    WITH RECURSIVE affected(id) AS (
        SELECT unnest(aliases || previous_anchors)
        UNION
        SELECT neighbor.id FROM affected AS endpoint
        CROSS JOIN LATERAL (
            SELECT link.canonical_id AS id FROM knowledge.identity_publication_link AS link
            WHERE link.alias_id = endpoint.id
            UNION
            SELECT link.alias_id FROM knowledge.identity_publication_link AS link
            WHERE link.canonical_id = endpoint.id
        ) AS neighbor
    ), paths(origin, endpoint) AS (
        SELECT edge.alias_id, edge.canonical_id
        FROM affected JOIN knowledge.identity_publication_link AS edge ON edge.alias_id = affected.id
        UNION
        SELECT paths.origin, edge.canonical_id
        FROM paths JOIN knowledge.identity_publication_link AS edge ON edge.alias_id = paths.endpoint
        WHERE paths.endpoint <> paths.origin
    ), evaluated AS (
        SELECT affected.id, EXISTS (
            SELECT FROM paths WHERE paths.origin = affected.id AND paths.endpoint = affected.id
        ) AS can_form_cycle
        FROM affected
    )
    UPDATE knowledge.identity_publication_anchor AS published
    SET can_form_cycle = evaluated.can_form_cycle
    FROM evaluated
    WHERE published.alias_id = evaluated.id AND published.can_form_cycle IS DISTINCT FROM evaluated.can_form_cycle;
END;
$$;

DROP VIEW knowledge.identity_publication_input;

-- A group may change when its decision or archived proof changes. Recheck
-- its recorded members and the other groups that share the same subject.
CREATE OR REPLACE FUNCTION knowledge.refresh_identity_proof_publication_after_write()
RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    changed_rows text;
    changed_methods text[];
    proof_alias text;
    adapter record;
    adapter_aliases uuid[];
    aliases uuid[] := '{}';
BEGIN
    changed_rows := CASE TG_OP
        WHEN 'INSERT' THEN 'written_identity_edges'
        WHEN 'DELETE' THEN 'previous_identity_edges'
        ELSE '(TABLE previous_identity_edges UNION ALL TABLE written_identity_edges)'
    END;
    proof_alias := CASE WHEN TG_NARGS = 3 THEN quote_ident(TG_ARGV[2]) ELSE 'NULL::uuid' END;
    EXECUTE format('SELECT ARRAY(SELECT DISTINCT method FROM %s AS changed)', changed_rows)
        INTO changed_methods;

    FOR adapter IN
        SELECT method, member_history_view FROM knowledge.identity_publication_proof_adapter
        WHERE method = ANY(changed_methods) AND member_history_view IS NOT NULL
    LOOP
        -- Another committed proof can introduce an affected companion while
        -- this writer waits to project. Read the history under the same lock.
        PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));
        EXECUTE format($query$
            WITH affected AS MATERIALIZED (
                SELECT DISTINCT rule_version, %1$I AS claim_observation_id, %2$I AS decision_observation_id,
                                %3$s AS recorded_alias
                FROM %4$s AS changed WHERE method = $1
            ), changed_proofs AS MATERIALIZED (
                SELECT history.rule_version, history.subject_id, history.alias_id
                FROM affected JOIN %5$s AS history USING (rule_version, claim_observation_id, decision_observation_id)
            ), subjects AS MATERIALIZED (
                SELECT rule_version, subject_id FROM changed_proofs
                UNION
                SELECT decision.rule_version, decision.subject_id
                FROM knowledge.identity_candidate AS decision
                JOIN affected USING (rule_version, claim_observation_id, decision_observation_id)
                WHERE decision.method = $1
            )
            SELECT ARRAY(
                SELECT alias_id FROM changed_proofs
                UNION
                SELECT recorded_alias FROM affected WHERE recorded_alias IS NOT NULL
                UNION
                SELECT subject_id FROM subjects
                UNION
                SELECT history.alias_id FROM subjects
                JOIN %5$s AS history USING (rule_version, subject_id)
            )
            $query$, TG_ARGV[0], TG_ARGV[1], proof_alias, changed_rows, adapter.member_history_view)
        INTO adapter_aliases USING adapter.method;

        aliases := aliases || adapter_aliases;
    END LOOP;

    PERFORM knowledge.refresh_identity_publication(aliases);
    RETURN NULL;
END;
$$;
