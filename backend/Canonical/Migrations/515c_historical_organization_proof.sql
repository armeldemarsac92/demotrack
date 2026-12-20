-- V validates a documented organization against a public position of the
-- accepted edition. A retained episode still needs both public observations.
DO $historical$
BEGIN
    IF to_regprocedure('read_model.biography_organization_proof(bigint)') IS NULL THEN
        RETURN;
    END IF;

    CREATE OR REPLACE FUNCTION read_model.biography_organization_proof(organization_id bigint)
    RETURNS bigint LANGUAGE sql STABLE STRICT AS $$
        SELECT role.observation_id
        FROM ingestion.organization_observation organization
        JOIN ingestion.batch origin ON origin.id = organization.batch_id
        JOIN ingestion.source accepted ON accepted.key = origin.source
        JOIN ingestion.position_observation role ON (role.batch_id, role.organization_key) =
            (organization.batch_id, organization.source_entity_id)
        JOIN LATERAL (
            SELECT FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
        ) visible ON true
        WHERE organization.observation_id = $1
          AND (origin.revision = accepted.revision OR EXISTS (
              SELECT FROM ingestion.position_history h
              JOIN ingestion.batch current ON current.id = h.batch_id
              JOIN ingestion.position_observation retained ON retained.observation_id = h.observation_id
              WHERE h.origin_id = role.observation_id AND retained.organization_key = organization.source_entity_id
                AND (current.source, current.revision) = (accepted.key, accepted.revision)
                AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = h.observation_id OFFSET 0)
          ))
        ORDER BY role.observation_id LIMIT 1;
    $$;
END;
$historical$;
