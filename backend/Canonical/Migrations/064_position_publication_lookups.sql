CREATE FUNCTION read_model.position_source_proofs_are_public(entry read_model.projected_position, kind text)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF entry.employer_person_id IS NOT NULL AND NOT EXISTS (
        SELECT FROM read_model.identity WHERE entity_id = entry.employer_person_id
    ) THEN
        RETURN false;
    END IF;
    IF entry.employer_position_observation_id IS NOT NULL AND NOT EXISTS (
        SELECT FROM ingestion.public_observation WHERE id = entry.employer_position_observation_id
    ) THEN
        RETURN false;
    END IF;
    IF kind = 'parliamentary_collaboration' THEN
        RETURN EXISTS (
            SELECT FROM ingestion.public_parliamentary_collaboration WHERE observation_id = entry.observation_id
        );
    END IF;
    RETURN true;
END;
$$;

CREATE OR REPLACE VIEW read_model.position AS
SELECT projected.observation_id, projected.person_id, projected.organization_id,
       detail.title, detail.normalized_title, detail.position_kind, detail.temporal_status,
       observation.observed_on, detail.effective_from, detail.effective_to,
       projected.source, projected.revision, projected.document_id,
       projected.external_id, observation.locator, observation.assertion_kind, observation.document_references,
       coalesce(detail.effective_from_precision, CASE WHEN detail.effective_from IS NOT NULL THEN 'day' END)
           AS effective_from_precision,
       coalesce(detail.effective_to_precision, CASE WHEN detail.effective_to IS NOT NULL THEN 'day' END)
           AS effective_to_precision,
       detail.temporal_conflict, detail.declared_retained,
       projected.employer_person_id, projected.employer_position_observation_id
FROM read_model.projected_position AS projected
JOIN ingestion.position_observation AS detail ON detail.observation_id = projected.observation_id
JOIN ingestion.public_observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS person ON person.entity_id = projected.person_id
LEFT JOIN read_model.identity AS organization ON organization.entity_id = projected.organization_id
WHERE (projected.organization_id IS NULL OR organization.entity_id IS NOT NULL)
  AND read_model.position_source_proofs_are_public(projected, detail.position_kind);
