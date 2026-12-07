CREATE INDEX position_observation_organization_proof_idx
    ON ingestion.position_observation (batch_id, organization_key, observation_id);

CREATE FUNCTION read_model.biography_organization_proof(organization_id bigint) RETURNS bigint
LANGUAGE sql STABLE STRICT AS $$
    SELECT role.observation_id
    FROM ingestion.organization_observation AS organization
    JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
    JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
    JOIN ingestion.position_observation AS role
        ON (role.batch_id, role.organization_key) = (organization.batch_id, organization.source_entity_id)
    JOIN ingestion.public_observation AS evidence ON evidence.id = role.observation_id
    WHERE organization.observation_id = $1
    ORDER BY role.observation_id LIMIT 1;
$$;

CREATE OR REPLACE VIEW read_model.identity AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id,
       CASE WHEN source = 'assemblee' AND starts_with(source_entity_id, 'assemblee:collaboration-person:')
            THEN 'provisional' ELSE 'source_identity' END AS identity_state
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
) AND (
    projected.source <> 'hatvp' OR projected.kind <> 'organization' OR EXISTS (
        SELECT FROM read_model.projected_position AS role
        JOIN ingestion.public_observation AS evidence ON evidence.id = role.observation_id
        WHERE role.organization_id = projected.entity_id AND role.source = projected.source
          AND role.document_id = projected.document_id AND role.source_record_id = projected.source_record_id
    )
) AND (
    projected.source <> 'entreprises' OR EXISTS (
        SELECT FROM read_model.legal_unit AS legal
        WHERE legal.observation_id = projected.observation_id AND legal.entity_id = projected.entity_id
    )
) AND (
    projected.source <> 'assemblee' OR NOT starts_with(projected.source_entity_id, 'assemblee:collaboration-person:')
    OR EXISTS (
        SELECT FROM ingestion.public_parliamentary_collaboration AS role
        WHERE role.person_id = projected.entity_id AND role.document_id = projected.document_id
    )
) AND (
    projected.kind <> 'organization' OR projected.source NOT IN ('biographies', 'ecologie-biographies', 'bercy-biographies')
    OR read_model.biography_organization_proof(projected.observation_id) IS NOT NULL
);
