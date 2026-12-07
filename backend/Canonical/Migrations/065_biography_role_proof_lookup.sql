CREATE OR REPLACE FUNCTION read_model.biography_organization_proof(organization_id bigint) RETURNS bigint
LANGUAGE sql STABLE STRICT AS $$
    SELECT proof.observation_id
    FROM ingestion.organization_observation AS organization
    JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
    JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
    JOIN LATERAL (
        SELECT role.observation_id
        FROM ingestion.position_observation AS role
        JOIN LATERAL (
            SELECT 1 FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
        ) AS visible ON true
        WHERE (role.batch_id, role.organization_key) = (organization.batch_id, organization.source_entity_id)
        ORDER BY role.observation_id LIMIT 1
    ) AS proof ON true
    WHERE organization.observation_id = $1;
$$;
