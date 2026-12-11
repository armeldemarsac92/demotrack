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

-- These keys describe source identities. They deliberately have no dependency
-- on the presence, publication, or internal identifiers of those records.
CREATE UNIQUE INDEX identity_exclusion_active_pair_idx
    ON knowledge.identity_exclusion (left_source, left_id, right_source, right_id) WHERE restored_at IS NULL;
CREATE INDEX identity_exclusion_active_right_idx
    ON knowledge.identity_exclusion (right_source, right_id, left_source, left_id) WHERE restored_at IS NULL;

CREATE FUNCTION knowledge.identity_exclusion_partners(entity_id uuid) RETURNS SETOF uuid
LANGUAGE sql STABLE STRICT AS $$
    SELECT other.id
    FROM knowledge.identity AS member
    JOIN knowledge.identity_exclusion AS exclusion
      ON (exclusion.left_source, exclusion.left_id) = (member.source, member.source_entity_id)
     AND exclusion.restored_at IS NULL
    JOIN knowledge.identity AS other
      ON (other.source, other.kind, other.source_entity_id) = (exclusion.right_source, 'person', exclusion.right_id)
    WHERE member.id = entity_id AND member.kind = 'person'
    UNION ALL
    SELECT other.id
    FROM knowledge.identity AS member
    JOIN knowledge.identity_exclusion AS exclusion
      ON (exclusion.right_source, exclusion.right_id) = (member.source, member.source_entity_id)
     AND exclusion.restored_at IS NULL
    JOIN knowledge.identity AS other
      ON (other.source, other.kind, other.source_entity_id) = (exclusion.left_source, 'person', exclusion.left_id)
    WHERE member.id = entity_id AND member.kind = 'person';
$$;

ALTER VIEW read_model.nominal_identity_link RENAME TO nominal_identity_link_evidence;
ALTER VIEW read_model.hatvp_parliament_identity_proof RENAME TO hatvp_parliament_identity_link_evidence;

CREATE VIEW read_model.identity_link_evidence AS
SELECT nominal.*, 'nominal_document'::text AS method, claim_observation_id AS canonical_observation_id,
       decision_observation_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.nominal_identity_link_evidence AS nominal
UNION ALL
SELECT link.canonical_id, link.alias_id, NULL::bigint, NULL::bigint, NULL::text, 1,
       'exact_provider_id', link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id
FROM knowledge.assemblee_identity_link AS link
JOIN LATERAL (
    SELECT source_record_id FROM ingestion.public_observation WHERE id = link.canonical_observation_id LIMIT 1
) AS current_proof ON true
JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = link.alias_observation_id LIMIT 1
) AS archive_proof ON true
UNION ALL
 (SELECT DISTINCT ON (proof.canonical_id, proof.alias_id) proof.canonical_id, proof.alias_id,
        NULL::bigint, NULL::bigint, proof.reference_id, 1, 'exact_hatvp_parliament_declaration',
        proof.canonical_observation_id, proof.alias_observation_id, proof.actor_key
  FROM read_model.hatvp_parliament_identity_link_evidence AS proof
  ORDER BY proof.canonical_id, proof.alias_id, proof.reference_id);

CREATE FUNCTION read_model.identity_link_excluded(first_id uuid, second_id uuid) RETURNS boolean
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
            CROSS JOIN LATERAL (
                SELECT link.alias_id AS id FROM read_model.identity_link_evidence AS link
                WHERE link.canonical_id = walk.visited_id
                UNION
                SELECT link.canonical_id AS id FROM read_model.identity_link_evidence AS link
                WHERE link.alias_id = walk.visited_id
            ) AS neighbor
            WHERE neighbor.id <> walk.endpoint_id AND NOT EXISTS (
                SELECT FROM knowledge.identity_exclusion_partners(walk.visited_id) AS partner WHERE partner = neighbor.id
            )
        )
        SELECT FROM blocked
        JOIN reachable ON (reachable.endpoint_id, reachable.visited_id) = (blocked.endpoint_id, blocked.blocked_id)
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT link.*
FROM read_model.identity_link_evidence AS link
WHERE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id);

CREATE VIEW read_model.nominal_identity_link AS
SELECT link.*
FROM read_model.nominal_identity_link_evidence AS link
WHERE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id);

CREATE VIEW read_model.hatvp_parliament_identity_proof AS
SELECT proof.*
FROM read_model.hatvp_parliament_identity_link_evidence AS proof
WHERE NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id);

CREATE OR REPLACE VIEW read_model.declared_parliamentary_employment AS
SELECT employment.observation_id, employment.person_id, employer.id AS employer_person_id,
       employment.employer_observation_id, employment.employer_position_observation_id,
       employment.employer_organization_id, employment.chamber,
       employment.started_on, employment.started_precision, employment.ended_on, employment.ended_precision
FROM read_model.projected_declared_parliamentary_employment AS employment
JOIN ingestion.person_observation AS actor ON actor.observation_id = employment.employer_observation_id
JOIN knowledge.identity_evidence AS source_actor ON source_actor.observation_id = employment.employer_observation_id
CROSS JOIN LATERAL (
    SELECT CASE WHEN source_actor.entity_id <> employment.employer_person_id
                     AND read_model.identity_link_excluded(employment.employer_person_id, source_actor.entity_id)
                THEN source_actor.entity_id ELSE employment.employer_person_id END AS id
) AS employer
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = ANY(CASE employment.chamber WHEN 'senat' THEN ARRAY['senat', 'senat-votes']
          ELSE ARRAY['assemblee', 'assemblee-archives', 'assemblee-votes'] END)
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (actor.source_entity_id, split_part(actor.source_entity_id, ':', 3),
          'canonical:person:' || actor.source_entity_id)
) AND NOT EXISTS (
    SELECT FROM ingestion.source AS accepted
    LEFT JOIN knowledge.source_projection AS published ON published.source = accepted.key
    WHERE accepted.key IN ('hatvp', 'assemblee', 'assemblee-archives', 'senat')
      AND accepted.revision <> coalesce(published.revision, 0)
) AND NOT EXISTS (
    SELECT FROM unnest(ARRAY[employment.observation_id, employment.person_observation_id,
        employment.declaration_observation_id, employment.employer_organization_observation_id,
        employment.employer_observation_id, employment.employer_position_observation_id, employment.chamber_observation_id,
        CASE WHEN employer.id = source_actor.entity_id THEN employment.employer_observation_id
             ELSE employment.canonical_employer_observation_id END]) AS proof(id)
    LEFT JOIN LATERAL (
        SELECT id FROM ingestion.public_observation AS visible WHERE visible.id = proof.id LIMIT 1
    ) AS visible ON true
    WHERE visible.id IS NULL
) AND NOT EXISTS (
    SELECT FROM read_model.projected_position AS organization_role
    JOIN ingestion.bodacc_mandate_check AS candidate ON candidate.position_observation_id = organization_role.observation_id
        AND candidate.outcome = 'confirmed'
    CROSS JOIN LATERAL (
        SELECT 1 FROM ingestion.verified_bodacc_mandate AS verified
        WHERE (verified.position_observation_id, verified.batch_id) = (candidate.position_observation_id, candidate.batch_id)
          AND verified.organization_id = employment.employer_organization_id LIMIT 1
    ) AS verified
    WHERE organization_role.organization_id = employment.employer_organization_id
);
