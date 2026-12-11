-- Take the projector's locks before changing the objects it reads.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

-- Direct links have their two endpoints in the confirmed decision. Proofs
-- which add or qualify endpoints still provide those endpoints separately.
ALTER TABLE knowledge.identity_publication_proof_adapter
    ADD COLUMN direct_rule_version integer CHECK (direct_rule_version > 0);

UPDATE knowledge.identity_publication_proof_adapter AS adapter
SET direct_rule_version = direct.rule_version
FROM (VALUES ('nominal_document', 2), ('official_position_affiliation', 1),
             ('named_document_citation', 1), ('exact_provider_id', 1)) AS direct(method, rule_version)
WHERE adapter.method = direct.method;

CREATE OR REPLACE VIEW knowledge.identity_publication_input AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id, decision.method
FROM knowledge.identity_candidate AS decision
JOIN knowledge.identity_publication_proof_adapter AS adapter
    ON (adapter.method, adapter.direct_rule_version) = (decision.method, decision.rule_version)
WHERE decision.state = 'confirmed'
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

CREATE VIEW knowledge.assemblee_confirmed_identity_pair AS
SELECT decision.reference_id AS source_entity_id, decision.claimant_id AS canonical_id, decision.subject_id AS alias_id,
       decision.claim_observation_id AS canonical_observation_id, decision.decision_observation_id AS alias_observation_id
FROM knowledge.identity_candidate AS decision
JOIN knowledge.identity_publication_proof_adapter AS adapter
    ON (adapter.method, adapter.direct_rule_version) = (decision.method, decision.rule_version)
WHERE decision.method = 'exact_provider_id' AND decision.state = 'confirmed';

CREATE OR REPLACE VIEW read_model.assemblee_identity_link_evidence AS
SELECT link.canonical_id, link.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       NULL::text AS reference_id, 1 AS rule_version, 'exact_provider_id'::text AS method,
       link.canonical_observation_id, link.alias_observation_id, current_proof.source_record_id AS provider_entity_id
FROM knowledge.assemblee_confirmed_identity_pair AS link
JOIN read_model.assemblee_provider_identity_proof AS current_proof
    ON (current_proof.entity_id, current_proof.observation_id, current_proof.source_entity_id) =
       (link.canonical_id, link.canonical_observation_id, link.source_entity_id) AND current_proof.source = 'assemblee'
JOIN read_model.assemblee_provider_identity_proof AS archive_proof
    ON (archive_proof.entity_id, archive_proof.observation_id, archive_proof.source_entity_id) =
       (link.alias_id, link.alias_observation_id, link.source_entity_id) AND archive_proof.source = 'assemblee-archives'
    AND archive_proof.source_record_id = current_proof.source_record_id;

-- Repoint the three readers that take part in evidence and career queries.
-- Keep their existing definitions and execution settings.
DO $$
DECLARE
    reader regprocedure;
    original text;
    updated text;
BEGIN
    FOREACH reader IN ARRAY ARRAY[
        'read_model.career_pair(uuid,text,text,text,text,text,uuid,date,date)'::regprocedure,
        'read_model.search_careers(text,text,text,text,text,text,uuid,date,date,uuid,integer)'::regprocedure,
        'knowledge.declared_parliamentary_employment_candidates(text[])'::regprocedure
    ] LOOP
        original := pg_get_functiondef(reader);
        updated := replace(original, 'knowledge.assemblee_identity_link AS ', 'knowledge.assemblee_confirmed_identity_pair AS ');
        IF updated = original THEN
            RAISE EXCEPTION 'Missing legacy Assembly pair in %', reader;
        END IF;
        EXECUTE updated;
    END LOOP;
END;
$$;

-- A preceding worker can finish its writes during a rolling update.
-- The compatibility table no longer supplies inputs to the shared projector.
DROP TRIGGER refresh_identity_publication_insert ON knowledge.assemblee_identity_link;
DROP TRIGGER refresh_identity_publication_update ON knowledge.assemblee_identity_link;
DROP TRIGGER refresh_identity_publication_delete ON knowledge.assemblee_identity_link;

SELECT knowledge.refresh_identity_publication(ARRAY(
    SELECT alias_id FROM knowledge.assemblee_confirmed_identity_pair
    UNION
    SELECT alias_id FROM knowledge.identity_publication_link WHERE method = 'exact_provider_id'
));
