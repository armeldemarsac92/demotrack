-- Only a split admitted against the common review of both successors can
-- establish the holder of a line. Each retained role keeps its own support.
ALTER TABLE knowledge.document_support
    ADD COLUMN reviewed_split_reference text,
    ADD COLUMN changed_in xid8,
    ADD CHECK (reviewed_split_reference IS NULL OR (
        hearing_review_id IS NOT NULL AND btrim(reviewed_split_reference) <> ''
    ));

CREATE INDEX document_support_reviewed_split ON knowledge.document_support (document_id, hearing_review_id, attempt_id, reviewed_split_reference)
WHERE reviewed_split_reference IS NOT NULL;

-- Selection includes withdrawn supports so a disappearing role retires the
-- applicable native decision. The other link methods retain their own keys.
CREATE INDEX reviewed_split_scope ON knowledge.document_support(source, scope) WHERE reviewed_split_reference IS NOT NULL;
CREATE INDEX reviewed_split_holder ON knowledge.document_support(source, person_key) WHERE reviewed_split_reference IS NOT NULL;
CREATE INDEX reviewed_split_employer ON knowledge.document_support(source, organization_key) WHERE reviewed_split_reference IS NOT NULL;
CREATE INDEX reviewed_split_support_change ON knowledge.document_support(changed_in)
    WHERE reviewed_split_reference IS NOT NULL AND changed_in IS NOT NULL;
CREATE TRIGGER mark_reviewed_split_support_change BEFORE UPDATE OF withdrawn_at ON knowledge.document_support
    FOR EACH ROW WHEN (NEW.reviewed_split_reference IS NOT NULL AND OLD.withdrawn_at IS DISTINCT FROM NEW.withdrawn_at)
    EXECUTE FUNCTION knowledge.mark_projection_change();

-- The existing anchor-change index excludes named citations for their own
-- projection. Here a citation can also be the competing independent anchor.
CREATE INDEX reviewed_split_citation_change ON knowledge.identity_candidate(changed_in)
    WHERE method = 'named_document_citation' AND changed_in IS NOT NULL;
CREATE INDEX reviewed_split_independent_evidence ON knowledge.identity_candidate(decision_observation_id)
    WHERE state = 'confirmed' OR method = 'reviewed_assembly_hearing_split';

CREATE VIEW knowledge.reviewed_hearing_role AS
SELECT s.document_id, s.hearing_review_id, s.attempt_id, s.ordinal, s.reviewed_split_reference AS reference_id,
       r.observation_id, r.person_id, holder.observation_id AS holder_id,
       employer.observation_id AS employer_id, holder.display_name AS holder_name,
       employer.normalized_name AS organization, s.external_id AS support_key
FROM knowledge.document_support s
JOIN knowledge.scope_projection projected ON (projected.source, projected.scope) = (s.source, s.scope)
JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) = (projected.source, projected.scope, projected.revision)
JOIN ingestion.observation o ON (o.batch_id, o.external_id) = (b.id, s.external_id)
JOIN read_model.projected_position r ON r.observation_id = o.id
JOIN ingestion.position_observation role ON role.observation_id = r.observation_id
    AND (role.person_key, role.organization_key) = (s.person_key, s.organization_key)
JOIN read_model.projected_identity holder ON holder.entity_id = r.person_id
    AND (holder.source, holder.kind, holder.source_entity_id) = (s.source, 'person', s.person_key)
JOIN read_model.projected_identity employer ON employer.entity_id = r.organization_id
    AND (employer.source, employer.kind, employer.source_entity_id) = (s.source, 'organization', s.organization_key)
JOIN ingestion.observation_document linked ON (linked.observation_id, linked.document_id) = (r.observation_id, s.document_id)
WHERE s.reviewed_split_reference IS NOT NULL AND s.withdrawn_at IS NULL
  AND role.position_kind = 'professional_affiliation' AND role.temporal_status = 'unknown'
  AND role.effective_from IS NULL AND role.effective_to IS NULL
  AND read_model.observation_is_published(r.observation_id)
  AND read_model.observation_is_published(holder.observation_id)
  AND read_model.observation_is_published(employer.observation_id);

-- Keep a view of independent links for the compact schema, whose publication
-- registry is not installed. The historical schema uses its existing protocol.
DO $$
BEGIN
    EXECUTE format('CREATE VIEW read_model.reviewed_hearing_other_links AS %s',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
END;
$$;

-- Candidate pairs provide the lookup keys. An independently visible proof
-- must still exist, since an accepted withdrawal can precede the next recheck.
CREATE FUNCTION read_model.reviewed_hearing_independent_anchors(witnesses uuid[])
RETURNS TABLE(canonical_id uuid, alias_id uuid)
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        RETURN QUERY
        SELECT DISTINCT prior.canonical_id, prior.alias_id
        FROM (
            SELECT pair.canonical_id, pair.alias_id FROM knowledge.confirmed_identity_pair pair
            WHERE pair.method <> 'reviewed_assembly_hearing_split'
              AND (pair.canonical_id = ANY(witnesses) OR pair.alias_id = ANY(witnesses))
            UNION
            SELECT pair.canonical_id, pair.alias_id FROM knowledge.identity_publication_link pair
            WHERE pair.method <> 'reviewed_assembly_hearing_split'
              AND (pair.canonical_id = ANY(witnesses) OR pair.alias_id = ANY(witnesses))
        ) prior
        WHERE EXISTS (
            SELECT FROM read_model.visible_identity_links_for_pair(prior.canonical_id, prior.alias_id, true,
                ARRAY['reviewed_assembly_hearing_split'])
        );
    ELSE
        IF NOT EXISTS (
            SELECT FROM knowledge.confirmed_identity_pair prior
            WHERE prior.method <> 'reviewed_assembly_hearing_split'
              AND (prior.canonical_id = ANY(witnesses) OR prior.alias_id = ANY(witnesses))
        ) THEN RETURN; END IF;
        RETURN QUERY
        SELECT DISTINCT prior.canonical_id, prior.alias_id
        FROM knowledge.confirmed_identity_pair prior
        WHERE prior.method <> 'reviewed_assembly_hearing_split'
          AND (prior.canonical_id = ANY(witnesses) OR prior.alias_id = ANY(witnesses))
          AND EXISTS (
              SELECT FROM read_model.reviewed_hearing_other_links proof
              WHERE (proof.canonical_id, proof.alias_id) = (prior.canonical_id, prior.alias_id)
              OFFSET 0
          );
    END IF;
END;
$$;

CREATE FUNCTION read_model.reviewed_hearing_competing_anchor(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM read_model.reviewed_hearing_independent_anchors(ARRAY[canonical, alias]) prior
        WHERE prior.alias_id = canonical OR prior.canonical_id = alias
           OR (prior.alias_id = alias AND prior.canonical_id <> canonical)
    )
$$;

-- Exclusions can change without rewriting an identity decision. Track only
-- the endpoints of exclusions made or restored in the current transaction.
ALTER TABLE knowledge.identity_exclusion ADD COLUMN changed_in xid8;
ALTER TABLE knowledge.identity_exclusion ALTER COLUMN changed_in SET DEFAULT pg_current_xact_id();
CREATE INDEX reviewed_split_exclusion_change ON knowledge.identity_exclusion(changed_in) WHERE changed_in IS NOT NULL;
CREATE TRIGGER mark_reviewed_split_exclusion_change BEFORE UPDATE OF restored_at ON knowledge.identity_exclusion
    FOR EACH ROW WHEN (OLD.restored_at IS DISTINCT FROM NEW.restored_at) EXECUTE FUNCTION knowledge.mark_projection_change();

CREATE FUNCTION read_model.reviewed_hearing_excluded(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT read_model.identity_link_excluded(canonical, alias, ARRAY['reviewed_assembly_hearing_split']);
$$;

CREATE VIEW read_model.reviewed_hearing_decision_proof AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.claim_observation_id, d.decision_observation_id,
       d.reference_id, d.rule_version, d.method,
       claim.holder_id AS canonical_observation_id, decision.holder_id AS alias_observation_id,
       NULL::text AS provider_entity_id
FROM knowledge.identity_candidate d
JOIN knowledge.reviewed_hearing_role claim ON (claim.observation_id, claim.person_id) = (d.claim_observation_id, d.claimant_id)
JOIN knowledge.reviewed_hearing_role decision ON (decision.observation_id, decision.person_id) = (d.decision_observation_id, d.subject_id)
WHERE (d.method, d.rule_version, d.state) = ('reviewed_assembly_hearing_split', 1, 'confirmed')
  AND (claim.document_id, claim.hearing_review_id, claim.attempt_id, claim.reference_id, claim.holder_name) =
      (decision.document_id, decision.hearing_review_id, decision.attempt_id, decision.reference_id, decision.holder_name)
  AND claim.organization <> decision.organization AND claim.ordinal <> decision.ordinal AND d.reference_id = claim.reference_id
  AND NOT EXISTS (SELECT FROM knowledge.reviewed_hearing_role other
      WHERE (other.document_id, other.hearing_review_id, other.attempt_id, other.reference_id) =
            (claim.document_id, claim.hearing_review_id, claim.attempt_id, claim.reference_id)
        AND other.observation_id NOT IN (claim.observation_id, decision.observation_id));

-- Use the current documentary basis of both hearing methods in the compact
-- exclusion walk. Their final publication views already consult that walk.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN
        EXECUTE format('CREATE OR REPLACE VIEW read_model.identity_exclusion_evidence AS %s
            UNION ALL SELECT canonical_id, alias_id, method FROM read_model.official_hearing_affiliation_link_evidence
            UNION ALL SELECT canonical_id, alias_id, method FROM read_model.reviewed_hearing_decision_proof',
            rtrim(pg_get_viewdef('read_model.identity_exclusion_evidence'::regclass), E'; \n'));
    END IF;
END;
$$;

CREATE VIEW read_model.reviewed_hearing_identity_link_evidence AS
SELECT p.* FROM read_model.reviewed_hearing_decision_proof p
WHERE NOT read_model.reviewed_hearing_competing_anchor(p.canonical_id, p.alias_id);

DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL THEN
        -- The old method and its reviewed historical markers remain valid on V;
        -- no previous confirmation is recreated or extended by this migration.
        EXECUTE format('CREATE OR REPLACE VIEW read_model.reviewed_assembly_hearing_decision_proof AS %s
            UNION ALL SELECT * FROM read_model.reviewed_hearing_decision_proof',
            rtrim(pg_get_viewdef('read_model.reviewed_assembly_hearing_decision_proof'::regclass), E'; \n'));
    ELSE
        EXECUTE format('CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS SELECT * FROM (%s) old
            UNION SELECT subject_id FROM knowledge.identity_candidate
            WHERE (method, rule_version, state) = (''reviewed_assembly_hearing_split'', 1, ''confirmed'')',
            rtrim(pg_get_viewdef('read_model.directory_alias_candidate'::regclass), E'; \n'));
    END IF;
END;
$$;

CREATE VIEW read_model.reviewed_hearing_identity_candidates AS
SELECT p.* FROM read_model.reviewed_hearing_identity_link_evidence p
WHERE NOT read_model.reviewed_hearing_excluded(p.canonical_id, p.alias_id)
  AND read_model.territorial_link_allowed(p.canonical_id, p.alias_id);

DO $$
BEGIN
    IF to_regclass('read_model.reviewed_assembly_hearing_identity_proof') IS NOT NULL THEN
        EXECUTE format('CREATE OR REPLACE VIEW read_model.reviewed_hearing_identity_candidates AS %s
            UNION ALL SELECT p.canonical_id, p.alias_id, p.claim_observation_id, p.decision_observation_id,
                p.reference_id, p.rule_version, p.method, holder.observation_id, peer.observation_id, p.provider_entity_id
            FROM read_model.reviewed_assembly_hearing_identity_proof p
            CROSS JOIN LATERAL (
                SELECT observation_id FROM read_model.published_identity WHERE entity_id = p.canonical_id
                ORDER BY revision DESC, observation_id DESC LIMIT 1
            ) holder
            CROSS JOIN LATERAL (
                SELECT observation_id FROM read_model.published_identity WHERE entity_id = p.alias_id
                ORDER BY revision DESC, observation_id DESC LIMIT 1
            ) peer
            WHERE NOT read_model.reviewed_hearing_excluded(p.canonical_id, p.alias_id)
              AND read_model.territorial_link_allowed(p.canonical_id, p.alias_id)
              AND NOT EXISTS (SELECT FROM read_model.reviewed_hearing_decision_proof native
                  WHERE (native.claim_observation_id, native.decision_observation_id) = (p.claim_observation_id, p.decision_observation_id))',
            rtrim(pg_get_viewdef('read_model.reviewed_hearing_identity_candidates'::regclass), E'; \n'));
    END IF;
END;
$$;

-- Identical reviewed groups in different editions may corroborate the same
-- relationship. Select one surviving pair with its exact two documentary roles.
CREATE FUNCTION read_model.reviewed_hearings_for_pair(representative uuid, member uuid)
RETURNS SETOF read_model.reviewed_hearing_identity_candidates
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY SELECT proof.* FROM read_model.reviewed_hearing_identity_candidates proof
    WHERE (proof.canonical_id, proof.alias_id) = (representative, member)
    ORDER BY reference_id, claim_observation_id, decision_observation_id LIMIT 1;
END;
$$;

CREATE VIEW read_model.reviewed_hearing_identity AS
SELECT pair.canonical_id, pair.alias_id, proof.claim_observation_id, proof.decision_observation_id,
       proof.reference_id, proof.rule_version, proof.method, proof.canonical_observation_id,
       proof.alias_observation_id, proof.provider_entity_id
FROM (
    SELECT DISTINCT claimant_id AS canonical_id, subject_id AS alias_id
    FROM knowledge.identity_candidate WHERE (method, rule_version, state) = ('reviewed_assembly_hearing_split', 1, 'confirmed')
) pair
CROSS JOIN LATERAL read_model.reviewed_hearings_for_pair(pair.canonical_id, pair.alias_id) proof;

DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.current_person_link AS SELECT * FROM (%s) old
        UNION SELECT canonical_id, alias_id FROM read_model.reviewed_hearing_identity',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
    EXECUTE format('CREATE OR REPLACE VIEW read_model.search_alias AS SELECT * FROM (%s) old
        UNION SELECT alias_id, canonical_id FROM read_model.reviewed_hearing_identity',
        rtrim(pg_get_viewdef('read_model.search_alias'::regclass), E'; \n'));
END;
$$;

CREATE FUNCTION read_model.reviewed_hearing_pieces(canonical uuid, alias uuid)
RETURNS TABLE(observation_id bigint, ordinal integer)
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT piece.id, piece.ordinal FROM read_model.reviewed_hearing_identity link
    CROSS JOIN LATERAL (VALUES (link.claim_observation_id, 1), (link.decision_observation_id, 2)) piece(id, ordinal)
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias)
$$;
