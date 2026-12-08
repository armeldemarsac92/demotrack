-- A catalogue name shared by the lobbying register and a prior signed cabinet
-- appointment prioritizes document collection. It does not resolve identities.
CREATE FUNCTION knowledge.mobility_opinion_career_priorities()
RETURNS TABLE (request_key text, bonus integer) LANGUAGE sql STABLE AS $$
    WITH on_registry AS MATERIALIZED (
        SELECT lead.request_key FROM knowledge.mobility_opinion_registry_leads() AS lead
    )
    SELECT lead.request_key, CASE WHEN EXISTS (
        SELECT FROM read_model.projected_nominal_decision AS decision
        JOIN ingestion.nominal_decision_observation AS act ON act.observation_id = decision.observation_id
        CROSS JOIN LATERAL (
            SELECT FROM read_model.cabinet_appointment_issuer AS proof
            WHERE proof.observation_id = decision.observation_id LIMIT 1
        ) AS signed
        WHERE decision.source = 'jorf' AND decision.normalized_name = opinion.normalized_subject_name
          AND act.cabinet_issuer IS NOT NULL AND act.decision_kind = 'nomination'
          AND act.published_on < opinion.opinion_on AND act.effective_on <= opinion.opinion_on
    ) THEN 15 ELSE 10 END
    FROM on_registry AS lead
    JOIN ingestion.source AS source ON source.key = 'ethics'
    JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
        (source.key, source.revision, '')
    JOIN ingestion.observation AS reference ON (reference.batch_id, reference.external_id) = (catalogue.id, lead.request_key)
    JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = reference.id;
$$;
