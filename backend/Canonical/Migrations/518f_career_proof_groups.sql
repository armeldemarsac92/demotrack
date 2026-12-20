-- V stores a cabinet relationship as two separate decisions which cite each other.
-- Read the validated evidence for this holder once inside the current snapshot.
-- No materialized state survives a revocation or a change of legal evidence.
DO $migration$
BEGIN
    IF to_regclass('knowledge.lobbying_confirmed_decision_evidence') IS NULL THEN
        RETURN;
    END IF;

    CREATE FUNCTION read_model.lobbying_careers_for(holder uuid)
    RETURNS SETOF read_model.visible_identity_link
    LANGUAGE sql STABLE STRICT ROWS 2 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
        WITH approved AS MATERIALIZED (
            SELECT link.*, count(*) OVER (PARTITION BY link.alias_id) AS proof_count
            FROM read_model.lobbying_documented_identity_proof link
            WHERE link.canonical_id = holder
              AND NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
        )
        SELECT proof.canonical_id, proof.alias_id, NULL::bigint, NULL::bigint,
               'siren:' || proof.siren, 2,
               CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
                    WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
                    ELSE 'lobbying_documented_management' END,
               proof.canonical_observation_id, proof.alias_observation_id, NULL::text
        FROM approved proof
        WHERE CASE
            WHEN proof.cabinet_decision_observation_id IS NULL THEN true
            WHEN proof.proof_count > 1 THEN read_model.has_complete_cabinet_identity_proof(proof.canonical_id, proof.alias_id)
            WHEN knowledge.is_lobbying_attested_employment(proof.publisher_position_observation_id) THEN true
            ELSE EXISTS (
                SELECT FROM knowledge.identity_evidence publisher
                WHERE (publisher.observation_id, publisher.entity_id) = (proof.publisher_person_observation_id, holder)
            ) OR EXISTS (
                SELECT FROM approved companion
                JOIN knowledge.position registry ON registry.observation_id = companion.registry_position_observation_id
                WHERE companion.alias_id <> proof.alias_id
                  AND companion.cabinet_decision_observation_id = proof.cabinet_decision_observation_id
                  AND companion.registry_position_observation_id = proof.registry_position_observation_id
                  AND registry.person_id IN (proof.alias_id, companion.alias_id)
            )
        END
    $$;

    -- The adapter and the directory must apply the same companion and
    -- exclusion checks, even when the caller only asks for one edge.
    CREATE OR REPLACE VIEW read_model.visible_lobbying_identity_link AS
    SELECT link.*
    FROM (SELECT DISTINCT canonical_id FROM knowledge.lobbying_confirmed_decision_evidence) holder
    CROSS JOIN LATERAL read_model.lobbying_careers_for(holder.canonical_id) link
    WHERE link.canonical_id = holder.canonical_id;

    -- Keep the compact path and the public index. A future adapter that
    -- supplies another proof view or pair lookup retains the generic path.
    CREATE OR REPLACE VIEW read_model.career_identity AS
    SELECT DISTINCT canonical_id, alias_id, 'lobbying_documented_cabinet'::text AS method, 2 AS rule_version,
           reference_id, canonical_observation_id, alias_observation_id
    FROM knowledge.current_career_support
    UNION ALL
    SELECT holder.canonical_id, publication.alias_id, link.method, link.rule_version, link.reference_id,
           link.canonical_observation_id, link.alias_observation_id
    FROM (SELECT DISTINCT canonical_id FROM knowledge.identity_publication_link WHERE method = 'documented_lobbying_career') holder
    CROSS JOIN LATERAL read_model.lobbying_careers_for(holder.canonical_id) link
    JOIN knowledge.identity_publication_link publication
      ON (publication.canonical_id, publication.alias_id) = (holder.canonical_id, link.alias_id)
    JOIN knowledge.identity_publication_proof_adapter adapter ON adapter.method = publication.method
    WHERE link.canonical_id = holder.canonical_id
      AND publication.method = 'documented_lobbying_career'
      AND adapter.proof_view = 'read_model.visible_lobbying_identity_link'::regclass
      AND adapter.pair_lookup IS NULL
      AND link.method IN ('lobbying_documented_cabinet', 'lobbying_documented_management')
      AND read_model.identity_link_allows_publication(link.canonical_id, link.alias_id)
    UNION ALL
    SELECT p.canonical_id, p.alias_id, link.method, link.rule_version, link.reference_id,
           link.canonical_observation_id, link.alias_observation_id
    FROM knowledge.identity_publication_link p
    JOIN knowledge.identity_publication_proof_adapter adapter USING (method)
    CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id) link
    WHERE p.method = 'documented_lobbying_career'
      AND (adapter.proof_view IS DISTINCT FROM 'read_model.visible_lobbying_identity_link'::regclass
           OR adapter.pair_lookup IS NOT NULL)
      AND link.method IN ('lobbying_documented_cabinet', 'lobbying_documented_management')
      AND read_model.identity_link_allows_publication(p.canonical_id, p.alias_id);
END;
$migration$;
