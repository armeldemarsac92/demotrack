-- Use the same catalogue match for public admission and for the archived witness.
CREATE FUNCTION ingestion.mobility_opinion_catalogue_witnesses(
    scope_key text, edition_id bigint, batch_revision bigint, opinion_date date)
RETURNS SETOF bigint LANGUAGE sql STABLE ROWS 1 AS $$
    SELECT entry.id
    FROM ingestion.source_scope AS scope
    JOIN ingestion.document AS notice ON notice.id = edition_id
    JOIN ingestion.source AS catalogue ON catalogue.key = 'ethics'
    JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) =
        (catalogue.key, catalogue.revision)
    JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projected.source, projected.revision)
    JOIN ingestion.observation_visible_at_source AS entry
        ON (entry.batch_id, entry.external_id) = (batch.id, scope_key)
    JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = entry.id
    WHERE (scope.source, scope.scope, scope.revision) = ('hatvp-mobility-opinions', scope_key, batch_revision)
      AND opinion.opinion_on = opinion_date AND opinion.reference_url = notice.url
      AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)',
                               'Création / reprise d''entreprise');
$$;

CREATE OR REPLACE FUNCTION ingestion.mobility_opinion_scope_is_public(
    scope_key text, edition_id bigint, batch_revision bigint, opinion_date date)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (SELECT FROM ingestion.mobility_opinion_catalogue_witnesses(
        scope_key, edition_id, batch_revision, opinion_date));
$$;

-- The transition's claim is the HATVP position. Its decision observation keeps
-- the JORF article, any heading, and the VISAS and SIGNATAIRES extracts and locators.
CREATE TABLE knowledge.nominal_cabinet_decision_evidence (
    transition_id bigint PRIMARY KEY REFERENCES knowledge.identity_resolution_transition (id),
    hatvp_person_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    hatvp_cabinet_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    jorf_person_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    catalogue_observation_id bigint NOT NULL REFERENCES ingestion.ethics_opinion_observation (observation_id)
);

CREATE FUNCTION knowledge.nominal_cabinet_proof_fingerprint(
    claim_id bigint, decision_id bigint, hatvp_person_id bigint, hatvp_cabinet_id bigint,
    jorf_person_id bigint, catalogue_id bigint)
RETURNS bytea LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT knowledge.identity_proof_fingerprint(jsonb_build_array(
        claim_id, decision_id, hatvp_person_id, hatvp_cabinet_id, jorf_person_id, catalogue_id));
$$;

CREATE VIEW knowledge.identity_confirmation_nominal_cabinet_archive AS
SELECT proof.*, first.claim_observation_id, first.decision_observation_id
FROM knowledge.identity_confirmation_audit_transition AS first
JOIN knowledge.nominal_cabinet_decision_evidence AS proof USING (transition_id)
WHERE (first.method, first.rule_version) = ('nominal_document', 2)
  AND first.proof_fingerprint = knowledge.nominal_cabinet_proof_fingerprint(
      first.claim_observation_id, first.decision_observation_id, proof.hatvp_person_observation_id,
      proof.hatvp_cabinet_observation_id, proof.jorf_person_observation_id, proof.catalogue_observation_id);

DO $migration$
BEGIN
    EXECUTE 'CREATE OR REPLACE VIEW knowledge.identity_confirmation_matching_archive AS ' ||
        rtrim(pg_get_viewdef('knowledge.identity_confirmation_matching_archive'::regclass), E';\n\r\t ') ||
        $append$
        UNION ALL
        SELECT transition_id FROM knowledge.identity_confirmation_nominal_cabinet_archive
        $append$;

    EXECUTE 'CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_observations AS ' ||
        rtrim(pg_get_viewdef('knowledge.identity_first_confirmation_observations'::regclass), E';\n\r\t ') ||
        $append$
        UNION ALL
        SELECT DISTINCT path.root_transition_id, input.observation_id
        FROM knowledge.identity_confirmation_nominal_cabinet_archive AS proof
        JOIN knowledge.identity_first_confirmation_proof_path AS path USING (transition_id)
        CROSS JOIN LATERAL unnest(ARRAY[proof.hatvp_person_observation_id, proof.hatvp_cabinet_observation_id,
                                       proof.jorf_person_observation_id, proof.catalogue_observation_id]) AS input(observation_id)
        $append$;
END
$migration$;
