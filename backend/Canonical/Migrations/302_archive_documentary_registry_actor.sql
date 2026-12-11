-- Recover the person from the exact declared roster row in the archived proof.
-- Use immutable observations so a replacement edition cannot change the witness.
CREATE FUNCTION knowledge.lobbying_documentary_registry_person(proof knowledge.lobbying_documented_identity_link)
RETURNS bigint LANGUAGE sql STABLE STRICT AS $$
    SELECT person.observation_id
    FROM ingestion.position_observation AS role
    JOIN ingestion.batch AS registry ON (registry.id, registry.source) = (role.batch_id, 'lobbying')
    JOIN ingestion.organization_observation AS organization
        ON (organization.observation_id, organization.batch_id, organization.source_entity_id) =
           (($1).registry_organization_observation_id, role.batch_id, role.organization_key)
    JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) = (role.batch_id, role.person_key)
    JOIN ingestion.observation AS registrant
        ON (registrant.id, registrant.source_record_id) = (organization.observation_id, organization.source_entity_id)
    JOIN ingestion.observation AS represented
        ON (represented.id, represented.source_record_id) = (role.observation_id, role.person_key)
    JOIN ingestion.observation AS named ON (named.id, named.source_record_id, named.locator) =
        (person.observation_id, represented.source_record_id, represented.locator)
    JOIN ingestion.position_observation AS publisher ON publisher.observation_id = ($1).publisher_position_observation_id
    JOIN ingestion.person_observation AS actor ON (actor.observation_id, actor.batch_id, actor.source_entity_id) =
        (($1).publisher_person_observation_id, publisher.batch_id, publisher.person_key)
    JOIN ingestion.organization_observation AS employer ON employer.observation_id = ($1).publisher_organization_observation_id
    JOIN knowledge.identity_evidence AS endpoint ON (endpoint.observation_id, endpoint.entity_id) =
        (($1).alias_observation_id, ($1).alias_id)
    WHERE role.observation_id = ($1).registry_position_observation_id
      AND role.position_kind = ($1).registry_role_kind
      AND organization.organization_kind = 'registered_interest_organization'
      AND organization.registry_identifiers = ARRAY['siren:' || ($1).siren]
      AND registrant.assertion_kind = 'declaration' AND registrant.visibility = 'public'
      AND represented.assertion_kind = 'declaration' AND represented.visibility = 'public'
      AND named.assertion_kind = 'declaration' AND named.visibility = 'public'
      AND registrant.locator ~ '^\$\.publications\[[0-9]+\]$'
      AND starts_with(represented.locator, registrant.locator)
      AND substr(represented.locator, length(registrant.locator) + 1) ~ CASE role.position_kind
          WHEN 'lobbying_representative' THEN '^\.collaborateurs\[[0-9]+\]$'
          WHEN 'registered_management' THEN '^\.dirigeants\[[0-9]+\]$'
      END
      AND endpoint.observation_id IN (actor.observation_id, person.observation_id)
      AND (
          (employer.batch_id, employer.source_entity_id) = (publisher.batch_id, publisher.organization_key)
          -- For an attested employment, the publisher organization is the legal-unit confirmation.
          OR (knowledge.is_lobbying_attested_employment(publisher.observation_id)
              AND actor.observation_id = ($1).canonical_observation_id
              AND employer.organization_kind = 'legal_unit'
              AND employer.registry_identifiers = organization.registry_identifiers
              AND EXISTS (SELECT FROM ingestion.batch AS legal WHERE (legal.id, legal.source) = (employer.batch_id, 'entreprises')))
      );
$$;

CREATE OR REPLACE FUNCTION knowledge.validate_lobbying_employer_registry_person() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.lobbying_documented_decision_evidence AS archived
        WHERE archived.transition_id = NEW.transition_id
          AND knowledge.lobbying_documentary_registry_person(archived.proof) = NEW.registry_person_observation_id
    ) THEN
        RAISE EXCEPTION 'Registry person does not match the archived documentary career proof'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;
