-- Keep the new organizational proof with the exact existing identity decision.
ALTER TABLE knowledge.lobbying_mobility_decision_evidence
    ADD COLUMN branch_relationship_observation_id bigint REFERENCES ingestion.relationship_observation (observation_id);

CREATE OR REPLACE VIEW knowledge.lobbying_documented_candidate AS
WITH attested AS MATERIALIZED (
    SELECT lead.proof FROM knowledge.lobbying_attested_employment_leads() AS lead
    WHERE (lead.proof).publisher_organization_observation_id IS NOT NULL
), reports AS MATERIALIZED (
    SELECT recent.*, NULL::bigint AS branch_relationship_observation_id
    FROM knowledge.lobbying_recent_mobility_candidates() AS recent
    UNION ALL
    SELECT * FROM knowledge.lobbying_branch_management_candidates()
), fallback AS MATERIALIZED (
    SELECT ROW(previous.*)::knowledge.lobbying_documented_identity_link AS proof,
           NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id
    FROM (
        SELECT * FROM knowledge.lobbying_documented_association_candidates()
        UNION
        SELECT * FROM knowledge.lobbying_documented_cabinet_candidates()
    ) AS previous
    WHERE read_model.lobbying_documented_proof_visible(ROW(previous.*)::knowledge.lobbying_documented_identity_link)
    UNION ALL
    SELECT * FROM reports
    UNION ALL
    SELECT employer.*, NULL::bigint FROM knowledge.lobbying_employer_affiliation_candidates() AS employer
    WHERE NOT EXISTS (
        SELECT FROM reports AS report
        WHERE (report.planned_position_observation_id, (report.proof).registry_position_observation_id) =
              (employer.planned_position_observation_id, (employer.proof).registry_position_observation_id)
    )
), evidence AS MATERIALIZED (
    SELECT attested.proof, NULL::bigint AS planned_position_observation_id, NULL::bigint AS planned_organization_observation_id,
           NULL::bigint AS legal_organization_observation_id, NULL::bigint AS branch_relationship_observation_id,
           true AS attested_employment
    FROM attested
    UNION ALL
    SELECT fallback.*, false AS attested_employment FROM fallback
    -- Keep independent contenders and the report or employer alias. Replace only
    -- the fallback for the same applicant, signed appointment and named roster row.
    WHERE NOT EXISTS (
        SELECT FROM attested AS exact
        WHERE ((exact.proof).canonical_id, (exact.proof).alias_id, (exact.proof).cabinet_decision_observation_id,
               (exact.proof).registry_position_observation_id) =
              ((fallback.proof).canonical_id, (fallback.proof).alias_id, (fallback.proof).cabinet_decision_observation_id,
               (fallback.proof).registry_position_observation_id)
    )
), visible AS (
    SELECT evidence.*, count(*) OVER (PARTITION BY (proof).canonical_id, (proof).alias_id) AS pair_proofs
    FROM evidence
    WHERE (proof).canonical_id <> (proof).alias_id
), distinct_pairs AS MATERIALIZED (
    SELECT visible.*, knowledge.lobbying_documentary_competition_scope(proof) AS competition_scope FROM visible
    WHERE pair_proofs = 1 AND NOT EXISTS (
        SELECT FROM visible AS duplicate
        WHERE duplicate.pair_proofs > 1 AND (
            (duplicate.proof).alias_id = (visible.proof).alias_id OR (
                (duplicate.proof).canonical_id = (visible.proof).canonical_id AND
                knowledge.lobbying_documentary_competition_scope(duplicate.proof) =
                    knowledge.lobbying_documentary_competition_scope(visible.proof)
            )
        )
    )
), incoming AS MATERIALIZED (
    SELECT coalesce(array_agg(proof), '{}') AS proofs FROM distinct_pairs
), allowed AS MATERIALIZED (
    SELECT distinct_pairs.* FROM distinct_pairs CROSS JOIN incoming
    WHERE NOT read_model.documentary_exclusion_applies((proof).canonical_id, (proof).alias_id, incoming.proofs)
)
SELECT (candidate.proof).*, candidate.proof AS evidence, candidate.competition_scope,
       candidate.planned_position_observation_id, candidate.planned_organization_observation_id,
       candidate.legal_organization_observation_id, candidate.branch_relationship_observation_id
FROM allowed AS candidate
WHERE (candidate.proof).cabinet_decision_observation_id IS NULL
   OR EXISTS (
       SELECT FROM knowledge.identity_evidence AS publisher
       WHERE publisher.observation_id = (candidate.proof).publisher_person_observation_id
         AND publisher.entity_id = (candidate.proof).canonical_id
   ) OR EXISTS (
       SELECT FROM allowed AS companion
       WHERE ((companion.proof).canonical_id, (companion.proof).cabinet_decision_observation_id,
              (companion.proof).registry_position_observation_id) =
             ((candidate.proof).canonical_id, (candidate.proof).cabinet_decision_observation_id, (candidate.proof).registry_position_observation_id)
         AND (companion.proof).alias_id <> (candidate.proof).alias_id
         AND (candidate.planned_position_observation_id IS NULL OR (
             companion.attested_employment OR (
                 companion.planned_position_observation_id = candidate.planned_position_observation_id AND
                 companion.branch_relationship_observation_id IS NOT DISTINCT FROM candidate.branch_relationship_observation_id AND
                 ((companion.proof).alias_observation_id = (companion.proof).publisher_person_observation_id) <>
                 ((candidate.proof).alias_observation_id = (candidate.proof).publisher_person_observation_id)
             )
         ))
   );

CREATE OR REPLACE FUNCTION read_model.lobbying_mobility_proof_visible(
    link knowledge.lobbying_documented_identity_link, mobility knowledge.lobbying_mobility_decision_evidence)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN knowledge.lobbying_recent_mobility_intent_is_current(
        link.former_position_observation_id, mobility.planned_position_observation_id,
        mobility.planned_organization_observation_id)
    AND NOT EXISTS (
        SELECT FROM unnest(ARRAY[link.canonical_observation_id, link.alias_observation_id,
            link.publisher_person_observation_id, link.publisher_organization_observation_id,
            link.registry_organization_observation_id, link.publisher_position_observation_id,
            link.registry_position_observation_id, link.former_position_observation_id,
            mobility.legal_organization_observation_id]) AS piece(id)
        WHERE NOT EXISTS (
            SELECT FROM ingestion.public_observation AS current
            JOIN ingestion.batch AS batch ON batch.id = current.batch_id
            WHERE current.id = piece.id AND read_model.career_edition_is_current(batch.source, batch.revision)
        )
    )
    AND EXISTS (
        SELECT FROM read_model.nominal_identity_link_evidence AS appointment
        WHERE (appointment.claim_observation_id, appointment.decision_observation_id, appointment.canonical_id) =
              (link.former_position_observation_id, link.cabinet_decision_observation_id, link.canonical_id)
          AND read_model.search_identity_is_current(appointment.alias_id)
          AND EXISTS (
              SELECT FROM read_model.cabinet_appointment_issuer AS issuer
              WHERE issuer.observation_id = appointment.decision_observation_id
          )
    )
    AND EXISTS (
        SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS registry
        WHERE (registry.canonical_observation_id, registry.alias_observation_id, registry.siren) =
              (mobility.legal_organization_observation_id, link.registry_organization_observation_id, link.siren)
    )
    AND CASE WHEN link.registry_role_kind = 'registered_management' THEN EXISTS (
        SELECT FROM ingestion.relationship_observation AS grouping
        JOIN ingestion.position_observation AS former ON former.observation_id = link.former_position_observation_id
            AND former.batch_id = grouping.batch_id
        JOIN ingestion.public_observation_by_id(grouping.observation_id) AS proof
            ON proof.assertion_kind = 'official_record' AND proof.batch_id = grouping.batch_id
        WHERE grouping.observation_id = mobility.branch_relationship_observation_id
          AND grouping.relationship_type = 'PART_OF'
    ) ELSE mobility.branch_relationship_observation_id IS NULL END;
END;
$$;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id,
       CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
            WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
LEFT JOIN ingestion.position_observation AS publisher_role ON publisher_role.observation_id = proof.publisher_position_observation_id
LEFT JOIN ingestion.batch AS publisher_batch ON publisher_batch.id = publisher_role.batch_id
LEFT JOIN LATERAL (
    SELECT mobility.legal_organization_observation_id, mobility.branch_relationship_observation_id
    FROM (
        SELECT event.id FROM knowledge.identity_resolution_transition AS event
        WHERE (event.claim_observation_id, event.decision_observation_id, event.method, event.rule_version) =
              (proof.canonical_observation_id, proof.alias_observation_id, 'documented_lobbying_career', 1)
        ORDER BY event.id DESC LIMIT 1
    ) AS transition
    JOIN knowledge.lobbying_mobility_decision_evidence AS mobility ON mobility.transition_id = transition.id
) AS recent ON true
CROSS JOIN LATERAL (VALUES
    (1, CASE WHEN proof.registry_role_kind = 'lobbying_representative' THEN 'lobbying_registry_representation'
             ELSE 'lobbying_registry_management' END, proof.registry_position_observation_id),
    (2, 'lobbying_registry_organization', proof.registry_organization_observation_id),
    (3, CASE WHEN publisher_batch.source = 'hatvp-mobility-opinions' THEN 'cabinet_mobility_employment'
             WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_role'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_report_role' ELSE 'publisher_management' END, proof.publisher_position_observation_id),
    (4, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_organization'
             WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_organization'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_registry_siren' ELSE 'publisher_siren' END, proof.publisher_organization_observation_id),
    (5, CASE WHEN publisher_batch.source = 'employer-affiliation' THEN 'cabinet_employer_actor'
             WHEN recent.legal_organization_observation_id IS NOT NULL THEN 'cabinet_report_actor'
             WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_mobility_opinion' ELSE 'publisher_biography' END, proof.publisher_person_observation_id),
    (6, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'former_ministerial_cabinet'
             WHEN proof.archived_mandate_observation_id IS NULL THEN 'former_ministerial_office'
             ELSE 'assembly_archive_mandate' END, proof.former_position_observation_id),
    (7, 'assembly_actor', CASE WHEN proof.archived_mandate_observation_id IS NOT NULL THEN proof.canonical_observation_id END),
    (8, 'assembly_export_mandate', proof.archived_mandate_observation_id),
    (9, 'appointment', proof.cabinet_decision_observation_id),
    (10, 'cabinet_registry_siren', recent.legal_organization_observation_id),
    (11, 'appointment_issuer', CASE WHEN recent.legal_organization_observation_id IS NOT NULL OR publisher_batch.source = 'hatvp-mobility-opinions'
                                   THEN proof.cabinet_decision_observation_id END),
    (12, 'documented_organization_branch', recent.branch_relationship_observation_id)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;

-- An affiliation at a documented branch leaves its position and organization
-- distinct from those of the roster's legal entity, including after rebuild.
CREATE OR REPLACE FUNCTION read_model.is_redundant_documented_position(canonical_id uuid, alias_id uuid, observation_id bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS corroborated
        WHERE (corroborated.canonical_id, corroborated.alias_id) = ($1, $2)
          AND NOT read_model.identity_link_excluded($1, $2)
          AND ((corroborated.registry_role_kind = 'registered_management'
                AND corroborated.cabinet_decision_observation_id IS NULL
                AND corroborated.registry_position_observation_id = $3)
            OR (corroborated.registry_role_kind IS NULL AND corroborated.former_position_observation_id = $3))
    );
$$;

CREATE OR REPLACE FUNCTION knowledge.project_graph_documentary_position_pairs() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    INSERT INTO knowledge.graph_documentary_position_pair (
        canonical_id, alias_id, primary_edge_id, supporting_edge_id, organization_anchor_id, organization_alias_id
    )
    WITH paired AS (
        SELECT proof.canonical_id, proof.alias_id,
               CASE WHEN proof.registry_role_kind = 'registered_management'
                    THEN proof.publisher_position_observation_id ELSE proof.archived_mandate_observation_id END AS primary_observation_id,
               CASE WHEN proof.registry_role_kind = 'registered_management'
                    THEN proof.registry_position_observation_id ELSE proof.former_position_observation_id END AS supporting_observation_id,
               proof.registry_role_kind = 'registered_management' AS registry_management
        FROM inserted_links AS proof
        WHERE (proof.registry_role_kind = 'registered_management' AND proof.cabinet_decision_observation_id IS NULL)
           OR proof.registry_role_kind IS NULL
    )
    SELECT pair.canonical_id, pair.alias_id, lead.edge_id, support.edge_id,
           CASE WHEN pair.registry_management THEN support.to_id ELSE lead.to_id END,
           CASE WHEN pair.registry_management THEN lead.to_id ELSE support.to_id END
    FROM paired AS pair
    JOIN read_model.graph_edge AS lead ON lead.observation_id = pair.primary_observation_id AND lead.fact_kind = 'position'
    JOIN read_model.graph_edge AS support ON support.observation_id = pair.supporting_observation_id AND support.fact_kind = 'position';
    RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.repair_graph_documentary_position_pairs() RETURNS void
LANGUAGE sql SET jit = off AS $$
    WITH desired AS MATERIALIZED (
        SELECT proof.canonical_id, proof.alias_id, lead.edge_id AS primary_edge_id, support.edge_id AS supporting_edge_id,
               CASE WHEN proof.registry_role_kind = 'registered_management' THEN support.to_id ELSE lead.to_id END AS organization_anchor_id,
               CASE WHEN proof.registry_role_kind = 'registered_management' THEN lead.to_id ELSE support.to_id END AS organization_alias_id
        FROM knowledge.lobbying_documented_identity_link AS proof
        JOIN read_model.graph_edge AS lead ON lead.fact_kind = 'position' AND lead.observation_id = CASE
            WHEN proof.registry_role_kind = 'registered_management' THEN proof.publisher_position_observation_id
            ELSE proof.archived_mandate_observation_id END
        JOIN read_model.graph_edge AS support ON support.fact_kind = 'position' AND support.observation_id = CASE
            WHEN proof.registry_role_kind = 'registered_management' THEN proof.registry_position_observation_id
            ELSE proof.former_position_observation_id END
        WHERE (proof.registry_role_kind = 'registered_management' AND proof.cabinet_decision_observation_id IS NULL)
           OR proof.registry_role_kind IS NULL
    ), deleted AS (
        DELETE FROM knowledge.graph_documentary_position_pair AS pair
        WHERE NOT EXISTS (SELECT FROM desired WHERE (desired.canonical_id, desired.alias_id) = (pair.canonical_id, pair.alias_id))
    )
    INSERT INTO knowledge.graph_documentary_position_pair AS pair
    SELECT * FROM desired
    ON CONFLICT (canonical_id, alias_id) DO UPDATE SET
        (primary_edge_id, supporting_edge_id, organization_anchor_id, organization_alias_id) =
        (EXCLUDED.primary_edge_id, EXCLUDED.supporting_edge_id, EXCLUDED.organization_anchor_id, EXCLUDED.organization_alias_id)
    WHERE pair IS DISTINCT FROM EXCLUDED;
$$;

CREATE OR REPLACE FUNCTION read_model.career_pair(anchor_id uuid, mode text, source_key text, role_kind text, sector_key text,
    proof_kind text, target_org uuid, from_date date, to_date date)
RETURNS bigint[] LANGUAGE plpgsql STABLE AS $$
DECLARE
    members uuid[];
    matched_positions bigint[];
    first_position read_model.career_fact;
    candidate read_model.career_fact;
    later_positions bigint[] := ARRAY[]::bigint[];
BEGIN
    IF NOT read_model.career_identity_is_current(anchor_id) THEN
        RETURN NULL;
    END IF;

    -- Only known exact links can affect grouping. Most source identities have no aliases.
    IF EXISTS (SELECT FROM knowledge.assemblee_identity_link AS link WHERE anchor_id IN (link.canonical_id, link.alias_id))
       OR EXISTS (SELECT FROM knowledge.identity_candidate AS link WHERE link.claimant_id = anchor_id AND link.state = 'confirmed')
       OR EXISTS (
           SELECT FROM knowledge.lobbying_documented_identity_link AS link
           WHERE link.canonical_id = anchor_id OR link.alias_id = anchor_id
       )
    THEN
        IF NOT EXISTS (SELECT FROM read_model.resolve_graph_node(anchor_id) AS resolved WHERE resolved.entity_id = anchor_id) THEN
            RETURN NULL;
        END IF;
        SELECT array_agg(member) INTO members
        FROM read_model.graph_members(anchor_id) AS member
        WHERE read_model.career_identity_is_current(member);
    ELSE
        members := ARRAY[anchor_id];
    END IF;

    IF mode = 'cabinet-to-lobbying' THEN
        SELECT ARRAY[link.former_position_observation_id, link.publisher_position_observation_id, link.registry_position_observation_id]
        INTO matched_positions
        FROM read_model.lobbying_documented_identity_proof AS link
        WHERE link.canonical_id = anchor_id AND link.cabinet_decision_observation_id IS NOT NULL
          AND link.registry_role_kind = 'lobbying_representative'
          AND link.alias_id = ANY(members)
          -- Use the same cabinet publication guard as the public identity link view.
          AND read_model.has_complete_cabinet_identity_proof(link.canonical_id, link.alias_id)
          AND EXISTS (
              SELECT FROM read_model.career_fact AS fact
              WHERE fact.observation_id IN (link.former_position_observation_id,
                    link.publisher_position_observation_id, link.registry_position_observation_id)
                AND (source_key IS NULL OR fact.source = source_key)
                AND (role_kind IS NULL OR fact.position_kind = role_kind)
                AND (sector_key IS NULL OR fact.documented_sector = sector_key)
                AND (proof_kind IS NULL OR fact.assertion_kind = proof_kind)
                AND (target_org IS NULL OR fact.organization_id = target_org OR (
                    fact.observation_id IN (link.publisher_position_observation_id, link.registry_position_observation_id) AND EXISTS (
                        SELECT FROM read_model.legal_unit AS unit
                        WHERE unit.siren = link.siren AND unit.entity_id = target_org
                    )
                ))
                AND (from_date IS NULL OR fact.window_end >= from_date)
                AND (to_date IS NULL OR fact.window_start <= to_date)
          )
        ORDER BY link.cabinet_decision_observation_id, link.registry_position_observation_id,
                 link.publisher_person_observation_id, link.publisher_position_observation_id, link.former_position_observation_id
        LIMIT 1;

        IF matched_positions IS NOT NULL THEN
            RETURN matched_positions;
        END IF;
    END IF;

    IF mode = 'institutional' THEN
        -- Both positions must match the search. Check their proofs as they are read in observation order.
        FOR candidate IN
            SELECT fact.*
            FROM read_model.career_fact AS fact
            LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
                AS verified ON true
            WHERE fact.person_id = ANY(members) AND fact.institutional
              AND (source_key IS NULL OR fact.source = source_key)
              AND (role_kind IS NULL OR fact.position_kind = role_kind)
              AND (sector_key IS NULL OR sector_key = CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector
                    THEN 'private' ELSE fact.documented_sector END)
              AND (proof_kind IS NULL OR fact.assertion_kind = proof_kind)
              AND (target_org IS NULL OR fact.organization_id = target_org OR EXISTS (
                   SELECT FROM read_model.legal_unit AS unit
                   WHERE unit.siren = verified.siren AND unit.entity_id = target_org
              ))
              AND (from_date IS NULL OR fact.window_end >= from_date)
              AND (to_date IS NULL OR fact.window_start <= to_date)
            ORDER BY fact.observation_id
        LOOP
            CONTINUE WHEN read_model.career_fact_proof_is_current(candidate, anchor_id) IS NOT TRUE;

            IF first_position.observation_id IS NULL THEN
                first_position := candidate;
            ELSIF (first_position.position_key <> candidate.position_key OR first_position.institution_key <> candidate.institution_key)
                  AND (first_position.institution_key, first_position.normalized_title) <>
                      (candidate.institution_key, candidate.normalized_title) THEN
                RETURN ARRAY[first_position.observation_id, candidate.observation_id];
            ELSE
                later_positions := array_append(later_positions, candidate.observation_id);
            END IF;
        END LOOP;

        -- A later pair is possible when the first verified position has no compatible second.
        SELECT ARRAY[first.observation_id, second.observation_id] INTO matched_positions
        FROM read_model.career_fact AS first
        JOIN read_model.career_fact AS second ON second.observation_id > first.observation_id
        WHERE first.observation_id = ANY(later_positions) AND second.observation_id = ANY(later_positions)
          AND (first.position_key <> second.position_key OR first.institution_key <> second.institution_key)
          AND (first.institution_key, first.normalized_title) <> (second.institution_key, second.normalized_title)
        ORDER BY first.observation_id, second.observation_id LIMIT 1;

        RETURN matched_positions;
    END IF;

    WITH roles AS MATERIALIZED (
        SELECT fact.*,
               CASE WHEN fact.documented_sector = 'unknown' AND verified.private_sector THEN 'private'
                    ELSE fact.documented_sector END AS sector,
               (target_org IS NULL OR fact.organization_id = target_org OR EXISTS (
                    SELECT FROM read_model.legal_unit AS unit
                    WHERE unit.siren = verified.siren AND unit.entity_id = target_org LIMIT 1
               )) AS organization_matches
        FROM read_model.career_fact AS fact
        LEFT JOIN LATERAL read_model.career_bodacc_identity(CASE WHEN fact.bodacc_candidate THEN fact.observation_id END)
            AS verified ON true
        WHERE fact.person_id = ANY(members)
          AND read_model.career_fact_proof_is_current(fact, anchor_id)
          AND CASE mode
              WHEN 'cabinet-to-lobbying' THEN fact.cabinet OR fact.lobbying
              WHEN 'collaboration-to-lobbying' THEN fact.collaboration OR fact.lobbying
              ELSE fact.documented_sector IN ('public', 'private') OR fact.bodacc_candidate
          END
    ), filtered AS MATERIALIZED (
        SELECT roles.*, organization_matches
            AND (source_key IS NULL OR roles.source = source_key)
            AND (role_kind IS NULL OR roles.position_kind = role_kind)
            AND (sector_key IS NULL OR roles.sector = sector_key)
            AND (proof_kind IS NULL OR roles.assertion_kind = proof_kind)
            AND (from_date IS NULL OR roles.window_end >= from_date)
            AND (to_date IS NULL OR roles.window_start <= to_date) AS matches_filters
        FROM roles
    )
    SELECT ARRAY[first.observation_id, second.observation_id] INTO matched_positions
    FROM filtered AS first
    JOIN filtered AS second ON first.observation_id <> second.observation_id
    WHERE CASE mode
        WHEN 'mixed' THEN first.sector = 'public' AND second.sector = 'private'
        WHEN 'public-to-private' THEN first.sector = 'public' AND second.sector = 'private' AND first.latest_end < second.earliest_start
        WHEN 'private-to-public' THEN first.sector = 'private' AND second.sector = 'public' AND first.latest_end < second.earliest_start
        WHEN 'cabinet-to-lobbying' THEN first.cabinet AND second.lobbying AND first.latest_end < second.earliest_start
        WHEN 'collaboration-to-lobbying' THEN first.collaboration AND second.lobbying AND first.latest_end < second.earliest_start
    END AND (first.matches_filters OR second.matches_filters)
    ORDER BY first.observation_id, second.observation_id LIMIT 1;

    RETURN matched_positions;
END;
$$;
