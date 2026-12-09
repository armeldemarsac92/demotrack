CREATE TABLE knowledge.identity_publication_link (
    alias_id uuid NOT NULL REFERENCES knowledge.identity (id),
    canonical_id uuid NOT NULL REFERENCES knowledge.identity (id),
    method text NOT NULL,
    PRIMARY KEY (alias_id, canonical_id, method)
);

CREATE INDEX identity_publication_link_canonical_idx
    ON knowledge.identity_publication_link (canonical_id, alias_id, method);

CREATE TABLE knowledge.identity_publication_anchor (
    alias_id uuid PRIMARY KEY REFERENCES knowledge.identity (id),
    canonical_id uuid REFERENCES knowledge.identity (id),
    can_form_cycle boolean NOT NULL DEFAULT false
);

CREATE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
WHERE (decision.method, decision.rule_version) IN (('nominal_document', 2), ('official_position_affiliation', 1))
  AND decision.state = 'confirmed'
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_provider_id'
FROM knowledge.assemblee_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'exact_hatvp_parliament_declaration'
FROM knowledge.hatvp_parliament_identity_link AS link
UNION ALL
SELECT proof.canonical_id, proof.hatvp_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT proof.canonical_id, proof.jorf_id, 'government_appointment'
FROM knowledge.government_identity_proof AS proof
UNION ALL
SELECT link.canonical_id, link.alias_id, 'senate_biography_mandates'
FROM knowledge.senate_biography_identity_link AS link
UNION ALL
SELECT link.canonical_id, link.alias_id, 'documented_lobbying_career'
FROM knowledge.lobbying_documented_identity_link AS link;

CREATE FUNCTION knowledge.refresh_identity_publication(aliases uuid[])
RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    previous_anchors uuid[];
BEGIN
    IF cardinality(aliases) = 0 THEN
        RETURN;
    END IF;

    -- A pair can be supported by several decisions or documents. Reconcile
    -- the affected alias as a whole so withdrawing one piece keeps the others.
    -- A cycle can involve aliases from different proof adapters. Serialize
    -- their projection independently of the locks on source identities.
    PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));
    SELECT ARRAY(
        SELECT DISTINCT canonical_id FROM knowledge.identity_publication_link WHERE alias_id = ANY(aliases)
    ) INTO previous_anchors;

    DELETE FROM knowledge.identity_publication_link AS published
    WHERE published.alias_id = ANY(aliases) AND NOT EXISTS (
        SELECT FROM knowledge.identity_publication_input AS support
        WHERE (support.alias_id, support.canonical_id, support.method) =
              (published.alias_id, published.canonical_id, published.method)
    );

    INSERT INTO knowledge.identity_publication_link (alias_id, canonical_id, method)
    SELECT DISTINCT alias_id, canonical_id, method
    FROM knowledge.identity_publication_input WHERE alias_id = ANY(aliases)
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

    -- Include the former anchors so removing an edge also rechecks any part
    -- of the graph that has become disconnected.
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

CREATE FUNCTION knowledge.refresh_identity_publication_after_write()
RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    previous_aliases uuid[] := '{}';
    written_aliases uuid[] := '{}';
BEGIN
    IF TG_OP <> 'INSERT' THEN
        SELECT ARRAY(
            SELECT DISTINCT (to_jsonb(edge)->>name)::uuid
            FROM previous_identity_edges AS edge CROSS JOIN unnest(TG_ARGV) AS column_name(name)
        ) INTO previous_aliases;
    END IF;

    IF TG_OP <> 'DELETE' THEN
        SELECT ARRAY(
            SELECT DISTINCT (to_jsonb(edge)->>name)::uuid
            FROM written_identity_edges AS edge CROSS JOIN unnest(TG_ARGV) AS column_name(name)
        ) INTO written_aliases;
    END IF;

    PERFORM knowledge.refresh_identity_publication(previous_aliases || written_aliases);
    RETURN NULL;
END;
$$;

-- Each existing proof adapter supplies the endpoints it owns. The same
-- projector records the resulting graph and detects competing anchors.
DO $$
DECLARE
    backing record;
    change record;
BEGIN
    FOR backing IN SELECT * FROM (VALUES
        ('identity_candidate', 'subject_id', NULL::text),
        ('assemblee_identity_link', 'alias_id', NULL),
        ('hatvp_parliament_identity_link', 'alias_id', NULL),
        ('government_identity_proof', 'hatvp_id', 'jorf_id'),
        ('senate_biography_identity_link', 'alias_id', NULL),
        ('lobbying_documented_identity_link', 'alias_id', NULL)
    ) AS source(table_name, alias_column, companion_column)
    LOOP
        FOR change IN SELECT * FROM (VALUES
            ('INSERT', 'NEW TABLE AS written_identity_edges'),
            ('UPDATE', 'OLD TABLE AS previous_identity_edges NEW TABLE AS written_identity_edges'),
            ('DELETE', 'OLD TABLE AS previous_identity_edges')
        ) AS event(operation, transitions)
        LOOP
            EXECUTE format(
                'CREATE TRIGGER refresh_identity_publication_%s AFTER %s ON knowledge.%I REFERENCING %s
                 FOR EACH STATEMENT EXECUTE FUNCTION knowledge.refresh_identity_publication_after_write(%L%s)',
                lower(change.operation), change.operation, backing.table_name, change.transitions, backing.alias_column,
                coalesce(', ' || quote_literal(backing.companion_column), '')
            );
        END LOOP;
    END LOOP;
END;
$$;

SELECT knowledge.refresh_identity_publication(
    ARRAY(SELECT DISTINCT alias_id FROM knowledge.identity_publication_input)
);

CREATE OR REPLACE VIEW knowledge.identity_link_candidate_endpoints AS
SELECT canonical_id, alias_id, method FROM knowledge.identity_publication_link;

-- Keep the source visibility checks live. Expiry, withdrawal or an accepted
-- edition can hide a proof before a projection has been refreshed.
CREATE OR REPLACE VIEW read_model.nominal_identity_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, NULLIF(candidate.reference_id, '') AS reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
JOIN read_model.position_documentary_names AS names ON names.observation_id = assignment.observation_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
WHERE candidate.method = 'nominal_document' AND candidate.state = 'confirmed' AND candidate.rule_version = 2
AND (assignment.source <> 'dila' OR read_model.career_edition_is_current(assignment.source, assignment.revision))
AND read_model.position_source_proofs_are_public(assignment, detail.position_kind) AND EXISTS (
    SELECT FROM read_model.nominal_decision AS decision
    WHERE decision.observation_id = candidate.decision_observation_id AND decision.subject_id = candidate.subject_id
      AND (candidate.reference_id <> '' OR (
          decision.decision_kind = 'nomination'
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
          AND EXISTS (
              SELECT FROM knowledge.dated_appointment_claim AS claim
              WHERE claim.observation_id = assignment.observation_id AND claim.claimant_id = claimant.entity_id
                AND claim.source = assignment.source AND claim.source <> decision.source
                AND claim.normalized_name = names.normalized_name AND claim.normalized_name = decision.normalized_name
                AND (decision.effective_on = claim.starts_on OR (
                    decision.effective_on IS NULL AND decision.signed_on = claim.starts_on
                    AND EXISTS (
                        SELECT FROM read_model.dated_appointment_signature AS signature
                        WHERE signature.observation_id = decision.observation_id
                    )
                ))
          )
      ))
) AND EXISTS (
    SELECT FROM ingestion.public_observation AS proof WHERE proof.id = assignment.observation_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = claimant.entity_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = organization.entity_id
);

CREATE VIEW read_model.visible_identity_link AS
SELECT link.*
FROM read_model.identity_link_evidence AS link
WHERE CASE link.method
    WHEN 'government_appointment' THEN read_model.has_complete_government_identity_proof(link.canonical_id, link.alias_id)
    WHEN 'lobbying_documented_cabinet' THEN read_model.has_complete_cabinet_identity_proof(link.canonical_id, link.alias_id)
    ELSE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
END;

CREATE FUNCTION read_model.identity_link_closes_cycle(canonical_id uuid, alias_id uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    RETURN EXISTS (
        WITH RECURSIVE reachable(id) AS (
            VALUES ($1)
            UNION
            SELECT edge.canonical_id
            FROM reachable
            JOIN knowledge.identity_publication_link AS edge ON edge.alias_id = reachable.id
            CROSS JOIN LATERAL (
                SELECT FROM read_model.visible_identity_link AS visible
                WHERE (visible.alias_id, visible.canonical_id) = (edge.alias_id, edge.canonical_id)
                LIMIT 1
            ) AS current
            WHERE reachable.id <> $2
        )
        SELECT FROM reachable WHERE id = $2
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT link.*
FROM read_model.visible_identity_link AS link
JOIN knowledge.identity_publication_anchor AS projected ON projected.alias_id = link.alias_id
WHERE (NOT projected.can_form_cycle OR NOT read_model.identity_link_closes_cycle(link.canonical_id, link.alias_id))
  AND (projected.canonical_id = link.canonical_id OR (projected.canonical_id IS NULL AND NOT EXISTS (
       SELECT FROM knowledge.identity_publication_link AS competing
       CROSS JOIN LATERAL (
           SELECT FROM read_model.visible_identity_link AS visible
           WHERE (visible.alias_id, visible.canonical_id) = (competing.alias_id, competing.canonical_id)
           LIMIT 1
       ) AS checked
       WHERE competing.alias_id = link.alias_id AND competing.canonical_id <> link.canonical_id
   )));

CREATE FUNCTION read_model.identity_anchor(requested_id uuid)
RETURNS uuid LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    projected_anchor uuid;
    can_form_cycle boolean;
    visible_anchor uuid;
BEGIN
    SELECT projected.canonical_id, projected.can_form_cycle INTO projected_anchor, can_form_cycle
    FROM knowledge.identity_publication_anchor AS projected WHERE projected.alias_id = requested_id;
    IF NOT FOUND THEN
        RETURN requested_id;
    END IF;

    -- A direct provider-only link has just one type of proof to check.
    IF projected_anchor IS NOT NULL AND NOT can_form_cycle AND NOT EXISTS (
        SELECT FROM knowledge.identity_publication_link
        WHERE alias_id = requested_id AND method <> 'exact_provider_id'
    ) THEN
        SELECT link.canonical_id INTO visible_anchor
        FROM read_model.assemblee_identity_link_evidence AS link
        WHERE (link.alias_id, link.canonical_id) = (requested_id, projected_anchor)
          AND NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
        LIMIT 1;
    ELSE
        SELECT link.canonical_id INTO visible_anchor
        FROM read_model.identity_link AS link WHERE link.alias_id = requested_id
        LIMIT 1;
    END IF;

    RETURN coalesce(visible_anchor, requested_id);
END;
$$;

CREATE OR REPLACE FUNCTION read_model.resolve_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    requested record;
    anchor uuid;
BEGIN
    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    anchor := read_model.identity_anchor(requested_id);
    IF anchor <> requested_id THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchor LIMIT 1;
        IF FOUND THEN
            RETURN;
        END IF;
    END IF;

    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
RETURNS TABLE (entity_id uuid, kind text, display_name text)
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off AS $$
DECLARE
    registered record;
    requested record;
    anchor_id uuid;
BEGIN
    SELECT stored.kind, stored.source INTO registered FROM knowledge.identity AS stored WHERE stored.id = requested_id;
    IF NOT FOUND THEN
        RETURN;
    END IF;
    IF registered.kind <> 'organization' THEN
        RETURN QUERY SELECT * FROM read_model.resolve_graph_node(requested_id);
        RETURN;
    END IF;

    SELECT visible.entity_id, visible.kind, visible.display_name INTO requested
    FROM read_model.identity AS visible WHERE visible.entity_id = requested_id LIMIT 1;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    anchor_id := read_model.documented_graph_organization_anchor(requested_id);
    IF anchor_id IS NULL AND registered.source = 'entreprises' THEN
        anchor_id := read_model.legal_unit_graph_registrant(requested_id);
    END IF;
    IF anchor_id IS NOT NULL THEN
        RETURN QUERY
        SELECT visible.entity_id, visible.kind, visible.display_name
        FROM read_model.identity AS visible WHERE visible.entity_id = anchor_id LIMIT 1;
        IF FOUND THEN
            RETURN;
        END IF;
    END IF;
    RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
END;
$$;
