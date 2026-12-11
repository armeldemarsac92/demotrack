CREATE FUNCTION read_model.identity_source_proof_is_public(entry read_model.projected_identity)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF entry.source = 'hatvp' AND entry.kind = 'organization' THEN
        RETURN EXISTS (
            SELECT FROM read_model.projected_position AS role
            JOIN LATERAL (
                SELECT 1 FROM ingestion.public_observation WHERE id = role.observation_id LIMIT 1
            ) AS evidence ON true
            WHERE role.organization_id = entry.entity_id AND role.source = entry.source
              AND role.document_id = entry.document_id AND role.source_record_id = entry.source_record_id
        );
    ELSIF entry.source = 'entreprises' THEN
        RETURN EXISTS (
            SELECT FROM read_model.legal_unit AS legal
            WHERE legal.observation_id = entry.observation_id AND legal.entity_id = entry.entity_id
        );
    ELSIF entry.source = 'assemblee' AND starts_with(entry.source_entity_id, 'assemblee:collaboration-person:') THEN
        RETURN EXISTS (
            SELECT FROM ingestion.public_parliamentary_collaboration AS role
            WHERE role.person_id = entry.entity_id AND role.document_id = entry.document_id
        );
    ELSIF entry.kind = 'organization' AND entry.source IN ('biographies', 'ecologie-biographies', 'bercy-biographies') THEN
        RETURN read_model.biography_organization_proof(entry.observation_id) IS NOT NULL;
    END IF;

    RETURN true;
END;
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
) AND read_model.identity_source_proof_is_public(projected);
