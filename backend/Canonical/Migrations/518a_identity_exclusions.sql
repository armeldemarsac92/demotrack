-- Install the shared exclusion keys on a fresh database. The restored
-- publication registry retains its own table, neighbor lookup and veto.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_exclusion') IS NOT NULL THEN RETURN; END IF;
    CREATE TABLE knowledge.identity_exclusion (
        id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
        left_source text COLLATE "C" NOT NULL,
        left_id text COLLATE "C" NOT NULL,
        right_source text COLLATE "C" NOT NULL,
        right_id text COLLATE "C" NOT NULL,
        revoked_at timestamptz NOT NULL DEFAULT clock_timestamp(),
        restored_at timestamptz,
        CHECK ((left_source, left_id) < (right_source, right_id))
    );
    CREATE UNIQUE INDEX identity_exclusion_active_pair_idx ON knowledge.identity_exclusion
        (left_source, left_id, right_source, right_id) WHERE restored_at IS NULL;
    CREATE INDEX identity_exclusion_active_right_idx ON knowledge.identity_exclusion
        (right_source, right_id, left_source, left_id) WHERE restored_at IS NULL;

    CREATE FUNCTION knowledge.identity_exclusion_partners(entity_id uuid) RETURNS SETOF uuid
    LANGUAGE sql STABLE STRICT AS $partners$
        SELECT other.id
        FROM knowledge.identity member
        JOIN knowledge.identity_exclusion exclusion
          ON (exclusion.left_source, exclusion.left_id) = (member.source, member.source_entity_id)
        JOIN knowledge.identity other
          ON (other.source, other.source_entity_id, other.kind) = (exclusion.right_source, exclusion.right_id, 'person')
        WHERE member.id = entity_id AND member.kind = 'person' AND exclusion.restored_at IS NULL
        UNION ALL
        SELECT other.id
        FROM knowledge.identity member
        JOIN knowledge.identity_exclusion exclusion
          ON (exclusion.right_source, exclusion.right_id) = (member.source, member.source_entity_id)
        JOIN knowledge.identity other
          ON (other.source, other.source_entity_id, other.kind) = (exclusion.left_source, exclusion.left_id, 'person')
        WHERE member.id = entity_id AND member.kind = 'person' AND exclusion.restored_at IS NULL
    $partners$;
END;
$$;

-- Keep evidence independent of its own publication veto. Dependent citation
-- and summary proofs can use those guarded independent anchors, so evaluate
-- them in a separate step when requested by the caller.
DO $compact$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN RETURN; END IF;

    -- Retain the two exact proof tests of identified_person_link (452) and
    -- retain their method so a caller can omit an individual proof family.
    CREATE VIEW read_model.unfiltered_identified_person_link AS
    SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
    FROM knowledge.identity_candidate decision
    WHERE (decision.rule_version, decision.state) = (1, 'confirmed')
      AND decision.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration')
      AND CASE WHEN decision.method = 'exact_provider_id' THEN 2 = (
          SELECT count(*) FROM (VALUES (decision.claimant_id, decision.claim_observation_id),
                                       (decision.subject_id, decision.decision_observation_id)) endpoint(id, proof)
          CROSS JOIN LATERAL (
              SELECT FROM read_model.identity person
              WHERE (person.entity_id, person.observation_id, person.source_entity_id) =
                    (endpoint.id, endpoint.proof, decision.reference_id) LIMIT 1
          ) visible)
      ELSE EXISTS (
          SELECT FROM read_model.parliament_proofs_for_pair(decision.claimant_id, decision.subject_id))
      END;
    EXECUTE format('CREATE OR REPLACE VIEW read_model.mandate_proof AS %s',
        rtrim(pg_get_viewdef('read_model.mandate_identity'::regclass), E'; \n'));

    CREATE VIEW read_model.identity_exclusion_evidence AS
    SELECT * FROM read_model.unfiltered_identified_person_link
    UNION ALL SELECT canonical_id, alias_id, 'signed_mandate_employment'
        FROM knowledge.current_career_support proof
        WHERE NOT EXISTS (
            SELECT FROM knowledge.position appointment, knowledge.position former
            WHERE (appointment.observation_id, former.observation_id) = (proof.appointment, proof.former)
              AND EXISTS (SELECT FROM knowledge.identity_exclusion_partners(appointment.person_id) p WHERE p = former.person_id)
        )
    UNION ALL SELECT canonical_id, alias_id, 'nominal_document' FROM read_model.supported_assignment
    UNION ALL SELECT canonical_id, alias_id, 'official_holder_attestation'
        FROM read_model.official_holder_current_proof_group proof
        WHERE (SELECT count(*) FROM read_model.projected_identity p
               WHERE p.entity_id IN (proof.canonical_id, proof.alias_id)
                 AND read_model.observation_is_published(p.observation_id)) = 2
    UNION ALL SELECT claimant_id, subject_id, 'dated_mandate' FROM read_model.mandate_proof
    UNION ALL SELECT d.canonical_id, member.alias_id, 'government_appointment'
        FROM read_model.current_government_resolution d
        CROSS JOIN LATERAL (VALUES (d.appointed_id), (d.declarant_id)) member(alias_id)
        WHERE d.state = 'confirmed'
          AND NOT EXISTS (SELECT FROM knowledge.identity_exclusion_partners(d.canonical_id) p
                          WHERE p IN (d.appointed_id, d.declarant_id))
          AND NOT EXISTS (SELECT FROM knowledge.identity_exclusion_partners(d.appointed_id) p
                          WHERE p = d.declarant_id);

    CREATE FUNCTION read_model.identity_exclusion_neighbors(member uuid, ignored_methods text[])
    RETURNS SETOF uuid LANGUAGE plpgsql STABLE STRICT SET jit = off AS $neighbors$
    BEGIN
        IF NOT EXISTS (
            SELECT FROM knowledge.confirmed_identity_pair p
            WHERE (p.canonical_id = member OR p.alias_id = member) AND NOT p.method = ANY(ignored_methods)
        ) THEN RETURN; END IF;

        RETURN QUERY
        SELECT CASE WHEN p.canonical_id = member THEN p.alias_id ELSE p.canonical_id END
        FROM read_model.identity_exclusion_evidence p
        WHERE (p.canonical_id = member OR p.alias_id = member) AND NOT p.method = ANY(ignored_methods);

        IF NOT 'named_document_citation' = ANY(ignored_methods) AND EXISTS (
            SELECT FROM knowledge.confirmed_identity_pair p WHERE p.method = 'named_document_citation'
              AND (p.canonical_id = member OR p.alias_id = member)
        ) THEN
            RETURN QUERY SELECT CASE WHEN p.canonical_id = member THEN p.alias_id ELSE p.canonical_id END
            FROM read_model.named_document_citation_evidence p
            WHERE p.canonical_id = member OR p.alias_id = member;
        END IF;
        IF NOT 'mandate_summary' = ANY(ignored_methods) AND EXISTS (
            SELECT FROM knowledge.confirmed_identity_pair p WHERE p.method = 'mandate_summary'
              AND (p.canonical_id = member OR p.alias_id = member)
        ) THEN
            RETURN QUERY SELECT CASE WHEN p.canonical_id = member THEN p.alias_id ELSE p.canonical_id END
            FROM read_model.mandate_summary_identity_link_evidence p
            WHERE p.canonical_id = member OR p.alias_id = member;
        END IF;
    END;
    $neighbors$;

    CREATE FUNCTION read_model.identity_link_excluded(canonical uuid, alias uuid, ignored_methods text[] DEFAULT ARRAY[]::text[])
    RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $veto$
    BEGIN
        IF NOT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) THEN
            RETURN false;
        END IF;
        IF EXISTS (SELECT FROM knowledge.identity_exclusion_partners(canonical) p WHERE p = alias) THEN
            RETURN true;
        END IF;
        -- The denied partner can occur at either end of the proposed link or
        -- through a documentary neighbor. Directly denied links never form
        -- part of this walk; candidate keys alone cannot establish a neighbor.
        RETURN EXISTS (
            WITH RECURSIVE blocked(endpoint, neighbor, partner) AS (
                SELECT canonical, alias, p FROM knowledge.identity_exclusion_partners(canonical) p
                UNION ALL
                SELECT alias, canonical, p FROM knowledge.identity_exclusion_partners(alias) p
            ), reachable(endpoint, visited) AS (
                SELECT DISTINCT endpoint, neighbor FROM blocked
                UNION
                SELECT walk.endpoint, next.id
                FROM reachable walk
                CROSS JOIN LATERAL read_model.identity_exclusion_neighbors(walk.visited, ignored_methods) next(id)
                WHERE next.id <> walk.endpoint AND NOT EXISTS (
                    SELECT FROM knowledge.identity_exclusion_partners(walk.visited) partner WHERE partner = next.id)
            )
            SELECT FROM reachable walk JOIN blocked b ON (b.endpoint, b.partner) = (walk.endpoint, walk.visited)
        );
    END;
    $veto$;

    -- These independent anchors are inputs to citation and summary evidence.
    -- Their own veto must therefore omit those two downstream methods. The
    -- dependent methods check the complete neighbor set at publication.
    CREATE FUNCTION read_model.independent_identity_excluded(canonical uuid, alias uuid)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $veto$
        SELECT read_model.identity_link_excluded(canonical, alias, ARRAY['named_document_citation', 'mandate_summary']);
    $veto$;

    CREATE OR REPLACE VIEW read_model.identified_person_link AS
    SELECT canonical_id, alias_id FROM read_model.unfiltered_identified_person_link
    WHERE NOT read_model.independent_identity_excluded(canonical_id, alias_id);

    CREATE OR REPLACE VIEW knowledge.career_piece AS
    SELECT proof.* FROM knowledge.current_career_support proof
    WHERE NOT read_model.independent_identity_excluded(proof.canonical_id, proof.alias_id)
      AND NOT EXISTS (
          SELECT FROM knowledge.position appointment, knowledge.position former
          WHERE (appointment.observation_id, former.observation_id) = (proof.appointment, proof.former)
            AND read_model.independent_identity_excluded(appointment.person_id, former.person_id)
      );
    CREATE OR REPLACE VIEW read_model.career_identity AS
    SELECT DISTINCT canonical_id, alias_id, 'lobbying_documented_cabinet'::text AS method, 2 AS rule_version,
           reference_id, canonical_observation_id, alias_observation_id
    FROM knowledge.career_piece;

    CREATE OR REPLACE VIEW read_model.cited_assignment AS
    SELECT * FROM read_model.supported_assignment
    WHERE NOT read_model.independent_identity_excluded(canonical_id, alias_id);

    CREATE OR REPLACE VIEW read_model.holder_support AS
    SELECT p.* FROM read_model.official_holder_current_proof_group p
    WHERE read_model.holder_anchor_allowed(p.canonical_id, p.alias_id)
      AND NOT read_model.independent_identity_excluded(p.canonical_id, p.alias_id);
    CREATE OR REPLACE VIEW read_model.independent_holder_anchor AS
    SELECT DISTINCT proof.canonical_id, proof.alias_id
    FROM read_model.official_holder_current_proof_group proof
    WHERE (SELECT count(*) FROM read_model.projected_identity p
           WHERE p.entity_id IN (proof.canonical_id, proof.alias_id)
             AND read_model.observation_is_published(p.observation_id)) = 2
      AND NOT read_model.independent_identity_excluded(proof.canonical_id, proof.alias_id);

    CREATE OR REPLACE FUNCTION read_model.government_dossier_allowed(canonical uuid, appointed uuid, declarant uuid)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $allowed$
        SELECT NOT read_model.independent_identity_excluded(canonical, appointed)
           AND NOT read_model.independent_identity_excluded(canonical, declarant)
           AND NOT read_model.independent_identity_excluded(appointed, declarant);
    $allowed$;

    CREATE OR REPLACE FUNCTION read_model.territorial_link_allowed(canonical uuid, alias uuid)
    RETURNS boolean LANGUAGE sql STABLE STRICT AS $allowed$
        SELECT NOT read_model.independent_identity_excluded(canonical, alias);
    $allowed$;
    CREATE OR REPLACE VIEW read_model.mandate_identity AS
    SELECT * FROM read_model.mandate_proof
    WHERE read_model.territorial_link_allowed(claimant_id, subject_id);
    CREATE OR REPLACE VIEW read_model.territorial_mandate_identity AS
    SELECT * FROM read_model.territorial_mandate_link_evidence
    WHERE read_model.territorial_link_allowed(canonical_id, alias_id);

    CREATE OR REPLACE VIEW read_model.visible_named_document_citation_link AS
    SELECT c.canonical_id, c.alias_id, c.method, c.rule_version, c.reference_id,
           c.canonical_observation_id, c.alias_observation_id
    FROM read_model.named_document_citation_evidence c
    WHERE NOT read_model.named_citation_competes(c.canonical_id, c.alias_id)
      AND NOT read_model.identity_link_excluded(c.canonical_id, c.alias_id);
    CREATE OR REPLACE VIEW read_model.mandate_summary_identity_support AS
    SELECT proof.* FROM read_model.mandate_summary_identity_link_evidence proof
    WHERE read_model.territorial_link_allowed(proof.canonical_id, proof.alias_id)
      AND NOT read_model.mandate_summary_competes(proof.canonical_id, proof.alias_id)
      AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id);
END;
$compact$;
