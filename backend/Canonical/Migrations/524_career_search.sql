-- Internal search keys. Public roles, memberships and their witnesses must
-- still be resolved against the same snapshot as the returned page.
CREATE VIEW read_model.career_search_fact AS
SELECT p.observation_id, p.person_id, p.organization_id, p.source, p.external_id,
       d.position_kind, d.normalized_title, d.organization_key, d.temporal_status,
       d.effective_from, d.effective_to, d.effective_from_precision, d.effective_to_precision,
       d.effective_from_raw, d.effective_to_raw, d.temporal_conflict, d.declared_retained,
       o.assertion_kind, o.observed_on, org.sector, org.original_type
FROM read_model.projected_position p
JOIN ingestion.position_observation d USING (observation_id)
JOIN ingestion.observation o ON o.id = d.observation_id
LEFT JOIN ingestion.organization_observation org
    ON (org.batch_id, org.source_entity_id) = (d.batch_id, d.organization_key);
