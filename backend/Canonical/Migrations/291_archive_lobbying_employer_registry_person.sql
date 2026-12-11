-- The registry role's batch and person key identify one immutable person observation.
-- Both aliases from an employer affiliation use the person from that same roster row.
CREATE FUNCTION knowledge.lobbying_employer_registry_person(proof knowledge.lobbying_documented_identity_link)
RETURNS bigint LANGUAGE sql STABLE STRICT AS $$
    SELECT person.observation_id
    FROM ingestion.position_observation AS role
    JOIN ingestion.batch AS registry ON (registry.id, registry.source) = (role.batch_id, 'lobbying')
    JOIN ingestion.organization_observation AS organization
        ON (organization.observation_id, organization.batch_id, organization.source_entity_id) =
           (($1).registry_organization_observation_id, role.batch_id, role.organization_key)
    JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
    JOIN ingestion.observation AS represented ON represented.id = role.observation_id
    JOIN ingestion.observation AS named ON (named.id, named.source_record_id, named.locator) =
        (person.observation_id, represented.source_record_id, represented.locator)
    JOIN ingestion.observation AS publisher ON publisher.id = ($1).publisher_position_observation_id
    JOIN ingestion.batch AS publication ON (publication.id, publication.source) = (publisher.batch_id, 'employer-affiliation')
    WHERE role.observation_id = ($1).registry_position_observation_id
      AND role.position_kind = ($1).registry_role_kind AND role.position_kind = 'lobbying_representative'
      AND represented.assertion_kind = 'declaration' AND represented.visibility = 'public'
      AND named.assertion_kind = 'declaration' AND named.visibility = 'public'
      AND represented.locator ~ '\.collaborateurs\[[0-9]+\]$'
      AND ($1).alias_observation_id IN (($1).publisher_person_observation_id, person.observation_id);
$$;

CREATE TABLE knowledge.lobbying_employer_registry_person_evidence (
    transition_id bigint PRIMARY KEY REFERENCES knowledge.lobbying_documented_decision_evidence (transition_id),
    registry_person_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id)
);

CREATE FUNCTION knowledge.validate_lobbying_employer_registry_person() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.lobbying_documented_decision_evidence AS archived
        WHERE archived.transition_id = NEW.transition_id
          AND knowledge.lobbying_employer_registry_person(archived.proof) = NEW.registry_person_observation_id
    ) THEN
        RAISE EXCEPTION 'Registry person does not match the archived employer affiliation proof'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER validate_lobbying_employer_registry_person
BEFORE INSERT OR UPDATE ON knowledge.lobbying_employer_registry_person_evidence
FOR EACH ROW EXECUTE FUNCTION knowledge.validate_lobbying_employer_registry_person();

DO $migration$
BEGIN
    EXECUTE 'CREATE OR REPLACE VIEW knowledge.identity_first_confirmation_observations AS ' ||
        rtrim(pg_get_viewdef('knowledge.identity_first_confirmation_observations'::regclass), E';\n\r\t ') ||
        $append$
        UNION ALL
        SELECT DISTINCT path.root_transition_id, witness.registry_person_observation_id
        FROM knowledge.identity_first_confirmation_proof_path AS path
        JOIN knowledge.identity_confirmation_matching_archive AS archive USING (transition_id)
        JOIN knowledge.identity_confirmation_audit_transition AS decision USING (transition_id)
        JOIN knowledge.lobbying_employer_registry_person_evidence AS witness USING (transition_id)
        WHERE witness.registry_person_observation_id <> decision.decision_observation_id
        $append$;
END
$migration$;
