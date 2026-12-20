-- Resolve withdrawals addressed to the source record even when it did
-- not have a separate alias on intake. Include already admitted editions.
CREATE INDEX observation_source_record_key ON ingestion.observation USING hash(source_record_id)
WHERE source_record_id <> external_id;

-- Documentary strategies may compare the same independently identified holder.
-- Neither citation nor mandate summaries can supply their own independent anchor.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        CREATE OR REPLACE VIEW read_model.independent_holder_anchor AS
        SELECT DISTINCT proof.canonical_id, proof.alias_id
        FROM read_model.official_holder_current_proof_group proof
        WHERE (SELECT count(*) FROM read_model.projected_identity p
               WHERE p.entity_id IN (proof.canonical_id, proof.alias_id)
                 AND read_model.observation_is_published(p.observation_id)) = 2
          AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id, ARRAY['named_document_citation', 'mandate_summary'])
          AND NOT EXISTS (
              SELECT FROM knowledge.identity_publication_link prior
              CROSS JOIN LATERAL read_model.visible_identity_links_for_pair(
                  prior.canonical_id, prior.alias_id, true, ARRAY['official_holder_attestation', 'named_document_citation', 'mandate_summary']
              ) supported
              WHERE prior.method NOT IN ('official_holder_attestation', 'named_document_citation', 'mandate_summary')
                AND (prior.alias_id = proof.canonical_id OR
                     (prior.alias_id = proof.alias_id AND prior.canonical_id <> proof.canonical_id))
          );
        CREATE VIEW read_model.independent_person_anchor AS
        SELECT p.canonical_id, p.alias_id FROM knowledge.identity_publication_link p
        WHERE p.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration', 'documented_lobbying_career', 'nominal_document', 'dated_mandate')
          AND EXISTS (
              SELECT FROM read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id, true, ARRAY['named_document_citation', 'mandate_summary']) proof
              WHERE proof.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration',
                                     'lobbying_documented_cabinet', 'lobbying_documented_management', 'nominal_document', 'dated_mandate')
          )
        UNION ALL SELECT canonical_id, alias_id FROM knowledge.current_career_support
        UNION ALL SELECT canonical_id, alias_id FROM read_model.independent_holder_anchor;
    ELSE
        CREATE VIEW read_model.independent_person_anchor AS
        SELECT canonical_id, alias_id FROM read_model.identified_person_link
        UNION ALL SELECT canonical_id, alias_id FROM read_model.career_identity
        UNION ALL SELECT canonical_id, alias_id FROM read_model.cited_assignment
        UNION ALL SELECT canonical_id, alias_id FROM read_model.independent_holder_anchor
        UNION ALL SELECT canonical_id, alias_id FROM read_model.territorial_mandate_identity;
    END IF;
END;
$$;

CREATE OR REPLACE VIEW read_model.named_act_independent_anchor AS
SELECT * FROM read_model.independent_person_anchor;

-- The restored publisher already checks competing links by pair.
-- On a fresh database, validate them only when a citation is present.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN
        CREATE FUNCTION read_model.named_citation_competes(root_id uuid, peer_id uuid)
        RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $competes$
            SELECT EXISTS (
                SELECT FROM read_model.independent_person_anchor prior
                WHERE (prior.alias_id = peer_id AND prior.canonical_id <> root_id)
                   OR prior.alias_id = root_id OR prior.canonical_id = peer_id
            )
        $competes$;

        CREATE OR REPLACE VIEW read_model.visible_named_document_citation_link AS
        SELECT c.canonical_id, c.alias_id, c.method, c.rule_version, c.reference_id,
               c.canonical_observation_id, c.alias_observation_id
        FROM read_model.named_document_citation_evidence c
        WHERE NOT read_model.named_citation_competes(c.canonical_id, c.alias_id);
    END IF;
END;
$$;

-- Check one holder and one chamber before visiting the older terms. Reuse
-- that order across the independent supports of the same identity.
ALTER FUNCTION ingestion.mandate_summary_withdrawn(bigint, bigint, boolean)
    SET join_collapse_limit = 1 SET plan_cache_mode = force_generic_plan;

-- A proof may belong to a different source identity than the representative.
-- It remains publishable only as long as that independent anchor is unambiguous.
CREATE FUNCTION read_model.mandate_summary_endpoint_supported(witness uuid, representative uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT EXISTS (SELECT FROM read_model.independent_person_anchor
                   WHERE (canonical_id, alias_id) = (representative, witness))
       AND NOT EXISTS (SELECT FROM read_model.independent_person_anchor
                       WHERE (alias_id = witness AND canonical_id <> representative)
                          OR canonical_id = witness OR alias_id = representative)
$$;

CREATE OR REPLACE VIEW read_model.mandate_summary_identity_link_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.claim_observation_id, d.decision_observation_id,
       NULL::text AS reference_id, d.rule_version, d.method,
       direction.root_proof AS canonical_observation_id, direction.peer_proof AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate d
JOIN knowledge.mandate_summary_support proof USING (claim_observation_id, decision_observation_id)
JOIN knowledge.identity_evidence canonical ON canonical.observation_id = proof.canonical_observation_id
JOIN knowledge.identity_evidence alias ON alias.observation_id = proof.alias_observation_id
-- Only the independent representative may already have aliases. The
-- other endpoint is the proof holder itself, regardless of its role.
CROSS JOIN LATERAL (VALUES
    (canonical.entity_id, alias.entity_id, proof.canonical_observation_id, proof.alias_observation_id),
    (alias.entity_id, canonical.entity_id, proof.alias_observation_id, proof.canonical_observation_id)
) direction(root_id, peer_id, root_proof, peer_proof)
WHERE direction.peer_id = d.subject_id AND (d.method, d.rule_version, d.state) = ('mandate_summary', 1, 'confirmed')
  AND NOT EXISTS (
      SELECT FROM unnest(proof.support_ids || ARRAY[proof.canonical_observation_id, proof.alias_observation_id]) piece(id)
      WHERE NOT read_model.observation_is_published(piece.id)
  )
  AND NOT ingestion.mandate_summary_withdrawn(proof.canonical_observation_id, proof.register_organization_id, true)
  AND NOT ingestion.mandate_summary_withdrawn(proof.alias_observation_id, proof.summary_organization_id, false)
  AND (direction.root_id = d.claimant_id OR read_model.mandate_summary_endpoint_supported(direction.root_id, d.claimant_id));

-- Keep large evidence readers out of unrelated identity query plans. Their
-- rights and competitors are still evaluated on every applicable pair.
CREATE FUNCTION read_model.mandate_summary_competes(root_id uuid, peer_id uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT EXISTS (
        SELECT FROM (SELECT * FROM read_model.established_person_link
                     UNION ALL SELECT canonical_id, alias_id FROM read_model.holder_identity
                     UNION ALL SELECT canonical_id, alias_id FROM read_model.territorial_mandate_identity) prior
        WHERE prior.alias_id = root_id OR (prior.alias_id = peer_id AND prior.canonical_id <> root_id)
    )
$$;

CREATE VIEW read_model.mandate_summary_identity_support AS
SELECT proof.* FROM read_model.mandate_summary_identity_link_evidence proof
WHERE read_model.territorial_link_allowed(proof.canonical_id, proof.alias_id)
  AND NOT read_model.mandate_summary_competes(proof.canonical_id, proof.alias_id);

-- Expose each person pair once to identity and graph readers, with the full
-- documentary support available through its evidence view and pieces function.
CREATE OR REPLACE VIEW read_model.mandate_summary_identity AS
SELECT DISTINCT ON (canonical_id, alias_id) * FROM read_model.mandate_summary_identity_support
ORDER BY canonical_id, alias_id, claim_observation_id, decision_observation_id;

-- Keep the terms in register order. Several summaries can share the same
-- chamber, terms and holder, but each distinct observation remains available.
CREATE VIEW read_model.mandate_summary_documents AS
SELECT canonical_id, alias_id, method, rule_version, reference_id, canonical_observation_id, alias_observation_id,
       array_agg(observation_id ORDER BY ordinal, observation_id) AS mandate_pieces
FROM (
    SELECT link.canonical_id, link.alias_id, link.method, link.rule_version, link.reference_id,
           link.canonical_observation_id, link.alias_observation_id, piece.id AS observation_id, min(piece.ordinality) AS ordinal
    FROM read_model.mandate_summary_identity_support link
    JOIN knowledge.mandate_summary_support proof USING (claim_observation_id, decision_observation_id)
    CROSS JOIN LATERAL unnest(proof.support_ids) WITH ORDINALITY AS piece(id, ordinality)
    GROUP BY link.canonical_id, link.alias_id, link.method, link.rule_version, link.reference_id,
             link.canonical_observation_id, link.alias_observation_id, piece.id
) support
GROUP BY canonical_id, alias_id, method, rule_version, reference_id, canonical_observation_id, alias_observation_id;

CREATE OR REPLACE FUNCTION read_model.mandate_summary_pieces(canonical uuid, alias uuid)
RETURNS TABLE(observation_id bigint, ordinal bigint) LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT piece.id, min(piece.ordinality) FROM read_model.mandate_summary_documents link
    CROSS JOIN LATERAL unnest(link.mandate_pieces) WITH ORDINALITY AS piece(id, ordinality)
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias)
    GROUP BY piece.id
$$;
