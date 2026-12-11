-- Catalogue names can prioritize a PDF check. They are never identity or employment evidence.
ALTER TABLE ingestion.ethics_opinion_observation ADD COLUMN normalized_subject_name text;

CREATE FUNCTION knowledge.mobility_opinion_registry_leads()
RETURNS TABLE (request_key text) LANGUAGE sql STABLE AS $$
    WITH named_opinions AS MATERIALIZED (
        SELECT reference.id, reference.external_id, opinion.normalized_subject_name
        FROM ingestion.source AS source
        JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) =
            (source.key, source.revision)
        JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
            (source.key, source.revision, '')
        JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.batch_id = catalogue.id
        JOIN ingestion.observation AS reference ON reference.id = opinion.observation_id
        WHERE source.key = 'ethics' AND opinion.normalized_subject_name IS NOT NULL
          AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)', 'Création / reprise d''entreprise')
    )
    SELECT opinion.external_id
    FROM named_opinions AS opinion
    WHERE EXISTS (
        SELECT
        FROM read_model.projected_identity AS person
        JOIN read_model.projected_position AS published ON (published.person_id, published.source, published.revision, published.document_id) =
            (person.entity_id, person.source, person.revision, person.document_id)
        JOIN ingestion.position_observation AS role ON role.observation_id = published.observation_id
        WHERE person.source = 'lobbying' AND person.kind = 'person' AND person.normalized_name = opinion.normalized_subject_name
          AND role.position_kind IN ('lobbying_representative', 'registered_management')
          AND read_model.source_edition_is_current(person.source, person.revision)
          AND EXISTS (
              SELECT FROM ingestion.public_observation_by_id(person.observation_id) AS name
              WHERE name.assertion_kind = 'declaration'
          )
          AND EXISTS (
              SELECT FROM ingestion.public_observation_by_id(role.observation_id) AS declaration
              WHERE declaration.assertion_kind = 'declaration'
          )
    ) AND EXISTS (SELECT FROM ingestion.public_observation_by_id(opinion.id));
$$;
