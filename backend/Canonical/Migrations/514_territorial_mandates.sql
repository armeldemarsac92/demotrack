ALTER TABLE ingestion.organization_observation
    ADD COLUMN registry_authority boolean NOT NULL DEFAULT false;
CREATE INDEX regional_council_batch ON ingestion.organization_observation (batch_id)
    WHERE organization_kind = 'regional_council';
CREATE INDEX territorial_mandate_decision ON knowledge.identity_candidate (decision_observation_id)
    WHERE (method, rule_version, state) = ('dated_mandate', 1, 'confirmed');

CREATE INDEX council_reference ON ingestion.organization_observation ((registry_identifiers[1]), observation_id)
    WHERE organization_kind = 'regional_council';

CREATE FUNCTION knowledge.refresh_decision_members(rule text, affected bigint[]) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        PERFORM knowledge.refresh_identity_publication(ARRAY(
            SELECT DISTINCT subject_id FROM knowledge.identity_candidate
            WHERE method = rule AND rule_version = 1
              AND (decision_observation_id = ANY(affected) OR claim_observation_id = ANY(affected))
        ));
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.refresh_citation_members(affected bigint[])
RETURNS void LANGUAGE sql AS $$
    SELECT knowledge.refresh_decision_members('named_document_citation', affected)
$$;

-- Rebuilding an unchanged decision does not fire the publication triggers.
-- Refresh the publication and its anchor for the replayed episodes only.
CREATE FUNCTION knowledge.refresh_dated_mandate_members(changed_batches uuid[])
RETURNS void LANGUAGE plpgsql AS $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        PERFORM knowledge.refresh_decision_members('dated_mandate', ARRAY(
            SELECT observation_id FROM ingestion.position_observation
            WHERE batch_id = ANY(changed_batches) AND position_kind = 'elected_mandate'
        ));
    END IF;
END;
$$;

-- Preserve registry authority already recorded in the historical schema.
DO $$
BEGIN
    IF to_regclass('knowledge.exact_identity_adapter') IS NOT NULL THEN
        UPDATE ingestion.organization_observation o SET registry_authority = true
        FROM ingestion.batch b JOIN knowledge.exact_identity_adapter a USING (source)
        WHERE o.batch_id = b.id AND o.organization_kind = 'regional_council'
          AND a.method = 'exact_regional_council' AND a.is_anchor;
    END IF;
END;
$$;

-- A previous record key is valid only for the stable identities attested
-- under that key. A later term may reuse the same row number.
CREATE TABLE ingestion.former_record_key (
    source text NOT NULL REFERENCES ingestion.source(key),
    former_key text NOT NULL,
    record_key text NOT NULL,
    PRIMARY KEY (source, former_key, record_key),
    CHECK (former_key <> record_key)
);

-- Restore typed mandates from the two legacy roles. The archived proof,
-- its identifier and the previous identity decisions remain unchanged.
DO $$
BEGIN
    IF to_regclass('knowledge.exact_identity_adapter') IS NULL THEN RETURN; END IF;
    UPDATE ingestion.position_observation p
    SET mandate_basis = CASE p.affiliation_identity_role WHEN 'reference' THEN 'Register' ELSE 'Exercise' END,
        mandate_role = 'regional_councillor', mandate_authorities = council.registry_identifiers
    FROM ingestion.organization_observation council
    WHERE (p.batch_id, p.organization_key) = (council.batch_id, council.source_entity_id)
      AND council.organization_kind = 'regional_council' AND council.sector = 'public'
      AND cardinality(council.registry_identifiers) = 1
      AND council.registry_identifiers[1] ~ '^insee:region:[0-9]{2}$'
      AND p.position_kind = 'elected_mandate' AND p.mandate_basis IS NULL
      AND p.affiliation_identity_role IN ('reference', 'mention')
      AND (p.affiliation_identity_role = 'reference') = council.registry_authority
      AND p.effective_from IS NOT NULL AND p.effective_from_precision = 'day'
      AND (p.effective_to IS NULL OR p.effective_to > p.effective_from) AND p.temporal_status <> 'planned';

    INSERT INTO ingestion.former_record_key (source, former_key, record_key)
    SELECT b.source, o.source_record_id, p.person_key
    FROM ingestion.position_observation p
    JOIN ingestion.batch b ON b.id = p.batch_id
    JOIN ingestion.observation o ON o.batch_id = p.batch_id AND o.external_id = p.person_key
    WHERE p.mandate_role = 'regional_councillor' AND p.mandate_basis = 'Exercise'
      AND o.kind = 'person' AND o.source_record_id <> p.person_key
    ON CONFLICT DO NOTHING;

    INSERT INTO ingestion.withdrawal (source, scope, external_id)
    SELECT w.source, w.scope, k.record_key
    FROM ingestion.withdrawal w
    JOIN ingestion.former_record_key k ON (k.source, k.former_key) = (w.source, w.external_id)
    WHERE w.scope = 'observation' ON CONFLICT DO NOTHING;
END;
$$;

-- An official territory identifier is scoped to the kind of institution.
CREATE OR REPLACE VIEW knowledge.regional_council_identifier_proof AS
SELECT council.source, detail.registry_identifiers[1] AS reference_id,
       council.entity_id, detail.observation_id
FROM ingestion.organization_observation detail
JOIN read_model.projected_identity projected ON projected.observation_id = detail.observation_id
JOIN LATERAL (
    SELECT entity_id, source FROM read_model.published_identity
    WHERE entity_id = projected.entity_id AND observation_id = detail.observation_id
      AND kind = 'organization' LIMIT 1
) council ON true
WHERE detail.organization_kind = 'regional_council' AND detail.sector = 'public'
  AND cardinality(detail.registry_identifiers) = 1
  AND detail.registry_identifiers[1] ~ '^insee:region:[0-9]{2}$'
  AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = detail.observation_id
              AND assertion_kind = 'official_record' OFFSET 0);

CREATE OR REPLACE VIEW read_model.regional_council_identity_link_evidence AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.claim_observation_id, decision.decision_observation_id, decision.reference_id,
       decision.rule_version, decision.method, anchor.observation_id AS canonical_observation_id,
       peer.observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate decision
JOIN ingestion.organization_observation anchor ON anchor.observation_id = decision.claim_observation_id
JOIN ingestion.organization_observation peer ON peer.observation_id = decision.decision_observation_id
WHERE (decision.method, decision.rule_version, decision.state) = ('exact_regional_council', 1, 'confirmed')
  AND anchor.registry_authority AND NOT peer.registry_authority
  AND EXISTS (
      SELECT FROM knowledge.regional_council_identifier_proof
      WHERE (entity_id, observation_id, reference_id) =
          (decision.claimant_id, decision.claim_observation_id, decision.reference_id) OFFSET 0
  )
  AND EXISTS (
      SELECT FROM knowledge.regional_council_identifier_proof
      WHERE (entity_id, observation_id, reference_id) =
          (decision.subject_id, decision.decision_observation_id, decision.reference_id) OFFSET 0
  );

-- Cheap lookup only. Public readers must still verify the complete
-- documentary proof, publication rights and any competing anchor.
CREATE VIEW knowledge.confirmed_identity_pair AS
SELECT claimant_id AS canonical_id, subject_id AS alias_id, method
FROM knowledge.identity_candidate WHERE state = 'confirmed';

CREATE FUNCTION read_model.territorial_link_allowed(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$ SELECT true $$;

CREATE VIEW read_model.mandate_proof AS SELECT * FROM read_model.mandate_identity;

-- A day-precise elected mandate uses the existing dated-mandate matcher.
-- Expose the exact person observations from each accepted mandate.
CREATE VIEW read_model.territorial_mandate_link_evidence AS
SELECT pair.claimant_id AS canonical_id, pair.subject_id AS alias_id,
       pair.claim_observation_id, pair.decision_observation_id,
       NULL::text AS reference_id, 1 AS rule_version, 'dated_mandate'::text AS method,
       anchor.observation_id AS canonical_observation_id, other.observation_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM read_model.mandate_proof pair
JOIN ingestion.position_observation role ON role.observation_id = pair.claim_observation_id
JOIN ingestion.position_observation peer ON peer.observation_id = pair.decision_observation_id
JOIN ingestion.person_observation anchor ON (anchor.batch_id, anchor.source_entity_id) = (role.batch_id, role.person_key)
JOIN ingestion.person_observation other ON (other.batch_id, other.source_entity_id) = (peer.batch_id, peer.person_key)
JOIN read_model.projected_identity canonical ON (canonical.entity_id, canonical.observation_id) =
    (pair.claimant_id, anchor.observation_id)
JOIN read_model.projected_identity alias ON (alias.entity_id, alias.observation_id) =
    (pair.subject_id, other.observation_id)
WHERE role.position_kind = 'elected_mandate'
  AND EXISTS (
      SELECT FROM read_model.published_identity
      WHERE entity_id = canonical.entity_id AND observation_id = canonical.observation_id AND kind = 'person' OFFSET 0
  )
  AND EXISTS (
      SELECT FROM read_model.published_identity
      WHERE entity_id = alias.entity_id AND observation_id = alias.observation_id AND kind = 'person' OFFSET 0
  );

CREATE VIEW read_model.territorial_mandate_identity AS
SELECT * FROM read_model.territorial_mandate_link_evidence;

-- The publication index selects candidate endpoints. The proof adapter
-- rechecks the full evidence and access rights at every public read.
CREATE VIEW knowledge.territorial_mandate_members AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id
FROM knowledge.identity_candidate d
JOIN ingestion.position_observation p ON p.observation_id = d.claim_observation_id
WHERE (d.method, d.rule_version, d.state) = ('dated_mandate', 1, 'confirmed')
  AND p.position_kind = 'elected_mandate';
CREATE VIEW knowledge.territorial_mandate_history AS
SELECT d.rule_version, d.claim_observation_id, d.decision_observation_id, d.subject_id, d.subject_id AS alias_id
FROM knowledge.identity_candidate d
JOIN ingestion.position_observation p ON p.observation_id = d.claim_observation_id
WHERE (d.method, d.rule_version) = ('dated_mandate', 1) AND p.position_kind = 'elected_mandate';

CREATE FUNCTION knowledge.regional_affiliation_retyped(reference_id bigint, mention_id bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.position_observation reference
        JOIN ingestion.position_observation mention ON mention.observation_id = mention_id
        WHERE reference.observation_id = reference_id
          AND (reference.mandate_role, reference.mandate_basis) = ('regional_councillor', 'Register')
          AND (mention.mandate_role, mention.mandate_basis) = ('regional_councillor', 'Exercise')
    )
$$;

DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL THEN
        -- The dated-mandate arbitration replaces publications from the old
        -- regional affiliation proof. Other historical affiliations keep
        -- their original publication and graph proof readers.
        CREATE VIEW knowledge.official_affiliation_publication_members AS
        SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id
        FROM knowledge.identity_candidate d
        WHERE (d.method, d.rule_version, d.state) = ('official_position_affiliation', 1, 'confirmed')
          AND NOT knowledge.regional_affiliation_retyped(d.claim_observation_id, d.decision_observation_id);
        CREATE VIEW knowledge.official_affiliation_publication_history AS
        SELECT d.rule_version, d.claim_observation_id, d.decision_observation_id, d.subject_id, d.subject_id AS alias_id
        FROM knowledge.identity_candidate d
        WHERE d.method = 'official_position_affiliation';
        UPDATE knowledge.identity_publication_proof_adapter
        SET direct_rule_version = NULL, members_view = 'knowledge.official_affiliation_publication_members',
            member_history_view = 'knowledge.official_affiliation_publication_history'
        WHERE method = 'official_position_affiliation';
        EXECUTE format('CREATE OR REPLACE VIEW read_model.official_position_affiliation_link_evidence AS
            SELECT old.* FROM (%s) old
            WHERE NOT knowledge.regional_affiliation_retyped(old.claim_observation_id, old.decision_observation_id)',
            rtrim(pg_get_viewdef('read_model.official_position_affiliation_link_evidence'::regclass), E'; \n'));
        EXECUTE format('CREATE OR REPLACE VIEW read_model.current_dated_official_position_fact AS
            SELECT old.* FROM (%s) old
            WHERE NOT knowledge.regional_affiliation_retyped(old.primary_observation_id, old.supporting_observation_id)',
            rtrim(pg_get_viewdef('read_model.current_dated_official_position_fact'::regclass), E'; \n'));
        CREATE OR REPLACE FUNCTION read_model.territorial_link_allowed(canonical uuid, alias uuid)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $allowed$
            SELECT NOT read_model.identity_link_excluded(canonical, alias)
              AND read_model.identity_link_allows_publication(canonical, alias)
        $allowed$;
        -- The generic office and edge proof readers use mandate_identity.
        -- Apply the same exclusions as the directory without making the
        -- publication registry depend on its own result.
        EXECUTE format('CREATE OR REPLACE VIEW read_model.mandate_proof AS %s',
            rtrim(pg_get_viewdef('read_model.mandate_identity'::regclass), E'; \n'));
        CREATE OR REPLACE VIEW read_model.mandate_identity AS
        SELECT pair.* FROM read_model.mandate_proof pair
        WHERE CASE WHEN EXISTS (
            SELECT FROM ingestion.position_observation role
            WHERE role.observation_id = pair.claim_observation_id AND role.position_kind = 'elected_mandate'
        ) THEN read_model.territorial_link_allowed(pair.claimant_id, pair.subject_id)
          ELSE true END;
        INSERT INTO knowledge.identity_publication_proof_adapter
            (method, proof_view, neighbor_view, members_view, member_history_view)
        VALUES ('dated_mandate', 'read_model.territorial_mandate_link_evidence', 'read_model.territorial_mandate_link_evidence',
                'knowledge.territorial_mandate_members', 'knowledge.territorial_mandate_history') ON CONFLICT DO NOTHING;
        CREATE OR REPLACE VIEW read_model.territorial_mandate_identity AS
        SELECT proof.* FROM read_model.territorial_mandate_link_evidence proof
        WHERE read_model.territorial_link_allowed(proof.canonical_id, proof.alias_id);
    ELSE
        CREATE FUNCTION read_model.equivalent_organization_anchor(requested_id uuid) RETURNS uuid
        LANGUAGE sql STABLE STRICT AS $anchor$
            SELECT (array_agg(canonical_id))[1] FROM read_model.regional_council_identity_link_evidence
            WHERE alias_id = requested_id HAVING count(DISTINCT canonical_id) = 1
        $anchor$;
        CREATE FUNCTION read_model.equivalent_organization_members(anchor_id uuid) RETURNS SETOF uuid
        LANGUAGE sql STABLE STRICT AS $members$
            SELECT alias_id FROM read_model.regional_council_identity_link_evidence
            WHERE canonical_id = anchor_id AND read_model.equivalent_organization_anchor(alias_id) = anchor_id
        $members$;
        CREATE OR REPLACE FUNCTION read_model.resolve_public_graph_node(requested_id uuid)
        RETURNS TABLE(entity_id uuid, kind text, display_name text)
        LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $node$
        DECLARE
            requested record;
            anchor uuid;
        BEGIN
            SELECT i.entity_id, i.kind, i.display_name INTO requested
            FROM read_model.published_identity AS i WHERE i.entity_id = requested_id LIMIT 1;
            IF NOT FOUND THEN RETURN; END IF;
            IF requested.kind = 'organization' THEN
                anchor := read_model.equivalent_organization_anchor(requested_id);
                IF anchor IS NULL THEN
                    SELECT (array_agg(binding.alias_id))[1] INTO anchor
                    FROM read_model.lobbying_legal_unit_identity_evidence AS binding
                    WHERE binding.canonical_id = requested_id HAVING count(*) = 1;
                END IF;
            ELSIF EXISTS (
                SELECT FROM knowledge.confirmed_identity_pair WHERE alias_id = requested_id
                  AND method <> 'dated_mandate'
            ) THEN
                anchor := read_model.directory_visible_anchor(requested_id);
            ELSIF EXISTS (
                SELECT FROM knowledge.confirmed_identity_pair WHERE alias_id = requested_id
                  AND method = 'dated_mandate'
            ) THEN
                SELECT (array_agg(canonical_id))[1] INTO anchor FROM read_model.territorial_mandate_identity
                WHERE alias_id = requested_id HAVING count(DISTINCT canonical_id) = 1;
            END IF;
            IF anchor <> requested_id THEN
                RETURN QUERY SELECT i.entity_id, i.kind, i.display_name
                FROM read_model.published_identity AS i WHERE i.entity_id = anchor LIMIT 1;
                IF FOUND THEN RETURN; END IF;
            END IF;
            RETURN QUERY SELECT requested.entity_id, requested.kind, requested.display_name;
        END;
        $node$;
        EXECUTE format('CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS SELECT * FROM (%s) old
            UNION ALL SELECT alias_id FROM read_model.territorial_mandate_link_evidence',
            rtrim(pg_get_viewdef('read_model.directory_alias_candidate'::regclass), E'; \n'));
    END IF;
END;
$$;

-- Preserve existing identity readers and add the two exact territorial proofs.
DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.current_person_link AS SELECT * FROM (%s) old
        UNION ALL SELECT canonical_id, alias_id FROM read_model.territorial_mandate_identity',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
    EXECUTE format('CREATE OR REPLACE VIEW read_model.search_alias AS SELECT * FROM (%s) old
        UNION SELECT alias_id, canonical_id FROM read_model.regional_council_identity_link_evidence
        UNION SELECT alias_id, canonical_id FROM read_model.territorial_mandate_identity',
        rtrim(pg_get_viewdef('read_model.search_alias'::regclass), E'; \n'));
END;
$$;

CREATE OR REPLACE FUNCTION read_model.graph_incidence(root_id uuid, root_kind text, after_id bigint)
RETURNS TABLE(members uuid[], hidden bigint[], additional bigint[])
LANGUAGE plpgsql STABLE STRICT ROWS 1 AS $$
DECLARE
    offices uuid[];
    restored boolean := to_regclass('knowledge.identity_publication_link') IS NOT NULL;
BEGIN
    members := ARRAY[root_id];
    hidden := '{}';
    additional := '{}';
    IF restored THEN
        IF root_kind = 'person' THEN
            members := members || ARRAY(SELECT read_model.public_graph_person_members(root_id));
        ELSE
            offices := members || ARRAY(SELECT read_model.equivalent_organization_members(root_id));
            members := offices || ARRAY(
                SELECT pair.organization_alias_id FROM read_model.consolidated_graph_position AS pair
                WHERE NOT pair.organization_position_only AND pair.organization_anchor_id = root_id
            );
            -- A corroborated office need not be a global organisation alias.
            additional := ARRAY(
                SELECT DISTINCT pair.primary_edge_id
                FROM read_model.current_dated_official_position_fact AS pair
                WHERE pair.organization_alias_id = ANY(offices) AND pair.organization_anchor_id <> ALL(members)
                  AND pair.primary_edge_id > after_id
            );
        END IF;

        hidden := ARRAY(
            SELECT pair.supporting_edge_id FROM read_model.consolidated_graph_position AS pair
            WHERE pair.supporting_edge_id > after_id AND NOT pair.organization_position_only
              AND CASE WHEN root_kind = 'person' THEN pair.canonical_id = root_id
                       ELSE pair.organization_anchor_id = root_id END
            UNION ALL
            SELECT pair.supporting_edge_id FROM knowledge.dated_official_position_fact AS pair
            WHERE pair.supporting_edge_id > after_id
              AND NOT knowledge.regional_affiliation_retyped(pair.primary_observation_id, pair.supporting_observation_id)
              AND CASE WHEN root_kind = 'person'
                       THEN pair.canonical_id = ANY(members) AND pair.alias_id = ANY(members)
                       ELSE pair.organization_anchor_id = ANY(offices) OR pair.organization_alias_id = ANY(offices) END
        );
    ELSIF root_kind = 'person' THEN
        IF EXISTS (
            SELECT FROM knowledge.confirmed_identity_pair WHERE canonical_id = root_id
              AND method <> 'dated_mandate'
        ) THEN
            members := members || ARRAY(
                SELECT alias_id FROM read_model.current_person_link WHERE canonical_id = root_id
            );
        ELSIF EXISTS (
            SELECT FROM knowledge.confirmed_identity_pair WHERE canonical_id = root_id
              AND method = 'dated_mandate'
        ) THEN
            members := members || ARRAY(
                SELECT alias_id FROM read_model.territorial_mandate_identity WHERE canonical_id = root_id
            );
        END IF;
    ELSE
        members := members || ARRAY(SELECT read_model.equivalent_organization_members(root_id));
    END IF;
    IF root_kind = 'organization' AND EXISTS (
        SELECT FROM knowledge.identity_candidate AS link WHERE link.subject_id = root_id
          AND link.method = 'exact_legal_unit_siren' AND link.rule_version = 1 AND link.state = 'confirmed'
    ) THEN
        members := members || ARRAY(
            SELECT (array_agg(link.canonical_id))[1]
            FROM read_model.lobbying_legal_unit_identity_evidence AS link
            WHERE link.alias_id = root_id HAVING count(*) = 1
        );
    END IF;
    -- An edge can be reached from either endpoint. The root was already
    -- resolved, as were the aliases returned by public_graph_person_members.
    members := ARRAY(
        SELECT DISTINCT member FROM unnest(members) AS candidate(member)
        WHERE member = root_id OR (restored AND root_kind = 'person') OR EXISTS (
            SELECT FROM read_model.resolve_public_graph_node(member) WHERE entity_id = root_id
        )
    );
    RETURN NEXT;
END;
$$;

-- The supporting edge stays available from its principal. A large assembly can
-- have hundreds of corroborated offices before the first page of distinct edges.
-- Collect this root's pairs first, then verify both endpoints in one set.
CREATE VIEW read_model.territorial_edge_pair AS
SELECT d.claim_observation_id AS principal, d.decision_observation_id AS witness,
       d.claimant_id AS anchor, d.subject_id AS alias, peer.edge_id,
       main.to_id AS principal_office, peer.to_id AS witness_office
FROM knowledge.identity_candidate d
JOIN read_model.graph_edge main ON main.fact_kind = 'position' AND main.observation_id = d.claim_observation_id
JOIN read_model.graph_edge peer ON peer.fact_kind = 'position' AND peer.observation_id = d.decision_observation_id
JOIN ingestion.position_observation role ON role.observation_id = d.claim_observation_id
JOIN ingestion.position_observation other ON other.observation_id = d.decision_observation_id
WHERE (d.method, d.rule_version, d.state) = ('dated_mandate', 1, 'confirmed')
  AND role.position_kind = 'elected_mandate'
  AND (role.mandate_basis = 'Appointment' OR role.effective_to IS NOT DISTINCT FROM other.effective_to);

CREATE FUNCTION read_model.territorial_graph_supports(root_kind text, members uuid[], after_id bigint)
RETURNS TABLE(supporting bigint[], aliases uuid[], anchors uuid[]) LANGUAGE plpgsql STABLE STRICT ROWS 1
SET jit = off SET plan_cache_mode = force_generic_plan AS $$
DECLARE
    selected bigint[];
BEGIN
    selected := ARRAY(
        SELECT edge_id FROM read_model.territorial_edge_pair
        WHERE CASE WHEN root_kind = 'person' THEN anchor = ANY(members) AND alias = ANY(members)
                   ELSE principal_office = ANY(members) AND witness_office = ANY(members) END
    );
    IF cardinality(selected) = 0 THEN
        supporting := '{}';
    ELSIF root_kind = 'person' THEN
        supporting := ARRAY(
            SELECT e.edge_id FROM (
                SELECT * FROM read_model.territorial_edge_pair WHERE edge_id = ANY(selected) OFFSET 0
            ) e
            WHERE EXISTS (
                SELECT FROM read_model.territorial_mandate_identity link
                WHERE (link.claim_observation_id, link.decision_observation_id) = (e.principal, e.witness) OFFSET 0
            )
        );
    ELSE
        -- Batch the current episode and person checks of mandate_identity.
        -- Both observations belong to the same batch. For a whole edition its
        -- active projection publishes both. Scoped observations need separate grants.
        -- A single, unambiguous hop also resolves the witness's other offices.
        -- Leave competing anchors and identity chains to the normal resolver.
        WITH pairs AS MATERIALIZED (
            SELECT * FROM read_model.territorial_edge_pair e
            WHERE edge_id = ANY(selected) AND read_model.territorial_link_allowed(e.anchor, e.alias)
        ), wanted AS (
            SELECT principal AS id, anchor AS person FROM pairs UNION SELECT witness, alias FROM pairs
        ), roles AS MATERIALIZED (
            SELECT visible.* FROM wanted w CROSS JOIN LATERAL (
                SELECT observation_id, person_id, organization_id FROM read_model.position
                WHERE observation_id = w.id AND person_id = w.person LIMIT 1
            ) visible
        ), active AS MATERIALIZED (
            SELECT w.id, w.person FROM wanted w
            JOIN knowledge.position p ON p.observation_id = w.id AND p.person_id = w.person
            JOIN roles r USING (observation_id, person_id, organization_id)
            JOIN ingestion.position_observation pos ON pos.observation_id = w.id
            JOIN ingestion.person_observation per ON (per.batch_id, per.source_entity_id) =
                (pos.batch_id, pos.person_key)
            JOIN ingestion.batch b ON b.id = pos.batch_id
            WHERE EXISTS (
                SELECT FROM read_model.identity i WHERE i.kind = 'person'
                  AND (i.entity_id, i.observation_id) = (w.person, per.observation_id) OFFSET 0
            )
              AND EXISTS (SELECT FROM knowledge.mandate_input m WHERE (m.observation_id, m.person_id) = (w.id, w.person))
              AND CASE WHEN b.publication_scope = '' THEN EXISTS (
                        SELECT FROM knowledge.source_projection g WHERE g.source = b.source AND g.revision = b.revision)
                       ELSE read_model.observation_is_published(per.observation_id) AND EXISTS (
                        SELECT FROM knowledge.published_revision g WHERE g.source = b.source AND g.revision = b.revision
                          AND g.scope = b.publication_scope AND g.visible) END
        )
        SELECT array_agg(m.edge_id) FILTER (WHERE m.edge_id > after_id),
               array_agg(m.alias ORDER BY m.edge_id) FILTER (WHERE can_resolve),
               array_agg(m.anchor ORDER BY m.edge_id) FILTER (WHERE can_resolve)
        INTO supporting, aliases, anchors
        FROM pairs m
        JOIN active a ON (a.id, a.person) = (m.principal, m.anchor)
        JOIN active b ON (b.id, b.person) = (m.witness, m.alias)
        CROSS JOIN LATERAL (
            SELECT NOT EXISTS (
                SELECT FROM knowledge.identity_candidate alt
                WHERE alt.state = 'confirmed'
                  AND (alt.subject_id = m.anchor OR (alt.subject_id = m.alias
                    AND alt.claimant_id <> m.anchor))
            ) AS can_resolve OFFSET 0
        ) resolution;
        supporting := coalesce(supporting, '{}');
    END IF;
    RETURN NEXT;
END;
$$;

DO $edge$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN RETURN; END IF;
    -- Isolate each predicate. A position lookup must not instantiate the
    -- publication plans for collaborations and relationships on every edge.
    CREATE OR REPLACE FUNCTION read_model.ordinary_graph_edge_is_public(edge read_model.graph_edge)
    RETURNS boolean LANGUAGE plpgsql STABLE STRICT COST 5000
    SET jit = off SET plan_cache_mode = force_generic_plan AS $visible$
    BEGIN
        IF edge.relationship_type = 'EMPLOYED_BY' THEN
            RETURN edge.fact_kind = 'position' AND edge.assertion_kind = 'official_record' AND EXISTS (
                SELECT FROM ingestion.public_parliamentary_collaboration AS role
                WHERE (role.observation_id, role.person_id, role.employer_person_id) =
                      (edge.observation_id, edge.from_id, edge.to_id)
                  AND (role.source, role.revision, role.document_id) = (edge.source, edge.revision, edge.document_id)
            );
        END IF;
        IF NOT EXISTS (
            SELECT FROM knowledge.published_revision AS published
            WHERE (published.source, published.revision) = (edge.source, edge.revision)
              AND published.visible
              AND CASE WHEN published.scope = '' THEN published.revision = (
                  SELECT latest.revision FROM ingestion.batch AS latest
                  WHERE latest.source = published.source AND latest.publication_scope = ''
                  ORDER BY latest.revision DESC LIMIT 1
              ) ELSE EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  WHERE (accepted.source, accepted.scope, accepted.revision) =
                      (published.source, published.scope, published.revision)) END
        ) THEN
            RETURN false;
        END IF;
        IF edge.fact_kind = 'relationship' THEN
            RETURN EXISTS (
                SELECT FROM read_model.relationship r
                WHERE (r.observation_id, r.subject_id, r.object_id, r.document_id) =
                      (edge.observation_id, edge.from_id, edge.to_id, edge.document_id)
            );
        END IF;
        RETURN EXISTS (
            SELECT FROM read_model.supported_position p
            JOIN ingestion.position_observation d USING (observation_id)
            WHERE (p.observation_id, p.person_id, p.organization_id, p.document_id) =
                  (edge.observation_id, edge.from_id, edge.to_id, edge.document_id)
              AND p.temporal_status <> 'planned'
              AND (p.position_kind <> 'parliamentary_collaboration'
                   OR (d.employer_person_key IS NULL AND d.employer_position_key IS NULL))
        );
    END;
    $visible$;
END;
$edge$;

DO $$
DECLARE
    restored uuid[];
    batch_id uuid;
BEGIN
    IF to_regclass('knowledge.exact_identity_adapter') IS NULL THEN RETURN; END IF;
    SELECT array_agg(DISTINCT b.id) INTO restored
    FROM ingestion.position_observation p
    JOIN ingestion.batch b ON b.id = p.batch_id
    JOIN knowledge.source_projection current ON (current.source, current.revision) = (b.source, b.revision)
    WHERE p.mandate_role = 'regional_councillor';
    IF restored IS NULL THEN RETURN; END IF;
    FOREACH batch_id IN ARRAY restored LOOP
        PERFORM knowledge.index_candidates(batch_id);
    END LOOP;
    PERFORM knowledge.reconcile_dated_mandates(restored);
    PERFORM knowledge.refresh_dated_mandate_members(restored);
    -- Some legacy publications may remain without any new decision transition.
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        PERFORM knowledge.refresh_identity_publication(ARRAY(
            SELECT DISTINCT d.subject_id FROM knowledge.identity_candidate d
            JOIN knowledge.identity_publication_link published ON
                (published.method, published.canonical_id, published.alias_id) = (d.method, d.claimant_id, d.subject_id)
            WHERE (d.method, d.rule_version, d.state) = ('official_position_affiliation', 1, 'confirmed')
              AND knowledge.regional_affiliation_retyped(d.claim_observation_id, d.decision_observation_id)
        ));
    END IF;
END;
$$;
