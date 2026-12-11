CREATE VIEW read_model.assemblee_identity_link_evidence AS
SELECT link.canonical_id, link.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       NULL::text AS reference_id, 1 AS rule_version, 'exact_provider_id'::text AS method,
       link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id AS provider_entity_id
FROM knowledge.assemblee_identity_link AS link
JOIN LATERAL (
    SELECT source_record_id FROM ingestion.public_observation WHERE id = link.canonical_observation_id LIMIT 1
) AS current_proof ON true
JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = link.alias_observation_id LIMIT 1
) AS archive_proof ON true;

-- A storage lookup establishes whether a method has any possible neighbors. The
-- evidence view still checks each candidate's source proofs and withdrawals.
CREATE FUNCTION read_model.identity_link_neighbors(member_id uuid) RETURNS SETOF uuid
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
BEGIN
    IF EXISTS (
        SELECT FROM knowledge.identity_candidate AS link WHERE link.state = 'confirmed' AND link.rule_version = 2
          AND (link.claimant_id = member_id OR link.subject_id = member_id)
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.nominal_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.assemblee_identity_link AS link WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.assemblee_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.hatvp_parliament_identity_link AS link WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.hatvp_parliament_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    -- If nominal evidence duplicates a government pair, it is already a neighbor.
    IF EXISTS (
        SELECT FROM knowledge.government_identity_proof AS proof
        WHERE proof.canonical_id = member_id OR proof.hatvp_id = member_id OR proof.jorf_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.government_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;

    IF EXISTS (
        SELECT FROM knowledge.senate_biography_identity_link AS link WHERE link.canonical_id = member_id OR link.alias_id = member_id
    ) THEN
        RETURN QUERY
        SELECT CASE WHEN link.canonical_id = member_id THEN link.alias_id ELSE link.canonical_id END
        FROM read_model.senate_biography_identity_link_evidence AS link
        WHERE link.canonical_id = member_id OR link.alias_id = member_id;
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION read_model.identity_link_excluded(first_id uuid, second_id uuid) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    first_partners uuid[];
    second_partners uuid[];
BEGIN
    -- In the common case there have been no active exclusions.
    IF NOT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) THEN
        RETURN false;
    END IF;

    first_partners := ARRAY(SELECT knowledge.identity_exclusion_partners(first_id));
    second_partners := ARRAY(SELECT knowledge.identity_exclusion_partners(second_id));
    IF second_id = ANY(first_partners) OR first_id = ANY(second_partners) THEN
        RETURN true;
    END IF;
    IF cardinality(first_partners) = 0 AND cardinality(second_partners) = 0 THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        WITH RECURSIVE blocked AS MATERIALIZED (
            SELECT first_id AS endpoint_id, second_id AS neighbor_id, partner AS blocked_id
            FROM unnest(first_partners) AS partner
            UNION ALL
            SELECT second_id, first_id, partner
            FROM unnest(second_partners) AS partner
        ), reachable(endpoint_id, visited_id) AS (
            SELECT DISTINCT endpoint_id, neighbor_id
            FROM blocked
            UNION
            -- A link incident to a denied endpoint also has to be kept out of
            -- publication when that link would connect it to its denied partner.
            -- Walk the documentary links with directly denied pairs removed.
            SELECT walk.endpoint_id, neighbor.id
            FROM reachable AS walk
            CROSS JOIN LATERAL read_model.identity_link_neighbors(walk.visited_id) AS neighbor(id)
            WHERE neighbor.id <> walk.endpoint_id AND NOT EXISTS (
                SELECT FROM knowledge.identity_exclusion_partners(walk.visited_id) AS partner WHERE partner = neighbor.id
            )
        )
        SELECT FROM reachable
        WHERE (endpoint_id = first_id AND visited_id = ANY(first_partners))
           OR (endpoint_id = second_id AND visited_id = ANY(second_partners))
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_link_evidence AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link_evidence AS nominal
UNION ALL
SELECT assembly.* FROM read_model.assemblee_identity_link_evidence AS assembly
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
        NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
        proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
  FROM read_model.hatvp_parliament_identity_link_evidence AS proof
  ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id)
UNION ALL
SELECT government.* FROM read_model.government_identity_link_evidence AS government
WHERE NOT EXISTS (
    SELECT FROM read_model.nominal_identity_link_evidence AS nominal
    WHERE (nominal.canonical_id, nominal.alias_id) = (government.canonical_id, government.alias_id)
)
UNION ALL
SELECT senate.* FROM read_model.senate_biography_identity_link_evidence AS senate;

CREATE FUNCTION read_model.has_complete_government_identity_proof(first_id uuid, second_id uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.government_identity_member AS member
        CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(member.hatvp_id) AS proof
        WHERE member.canonical_id = first_id AND member.alias_id = second_id
          AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.hatvp_id)
          AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.jorf_id)
    );
$$;

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT link.*
FROM read_model.identity_link_evidence AS link
WHERE CASE WHEN link.method = 'government_appointment'
    THEN read_model.has_complete_government_identity_proof(link.canonical_id, link.alias_id)
    ELSE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
END;

CREATE VIEW read_model.identity_link_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id, 'government_appointment'::text AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.government_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, 'directory_affiliation'::text, proof.dila_observation_id),
    (2, 'appointment', proof.jorf_observation_id),
    (3, 'declaration', proof.hatvp_declaration_observation_id),
    (4, 'declared_mandate', proof.hatvp_observation_id)
) AS piece(ordinal, kind, observation_id)
UNION ALL
SELECT proof.canonical_id, proof.alias_id, 'senate_biography_mandates'::text,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.senate_biography_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, 'senate_member'::text, proof.canonical_observation_id),
    (2, 'official_biography', proof.biography_position_observation_id),
    (3, 'first_senate_mandate', proof.first_mandate_observation_id),
    (4, 'last_senate_mandate', nullif(proof.last_mandate_observation_id, proof.first_mandate_observation_id))
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;
