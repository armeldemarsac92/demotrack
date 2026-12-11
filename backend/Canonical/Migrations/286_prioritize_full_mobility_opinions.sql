ALTER TABLE ingestion.ethics_opinion_observation
    ADD COLUMN publication_format text CHECK (publication_format IN ('in_extenso', 'summary'));

CREATE FUNCTION knowledge.mobility_opinion_documentary_priorities()
RETURNS TABLE (request_key text, bonus integer) LANGUAGE sql STABLE AS $$
    -- A full document can outweigh the five-point difference for recency.
    -- Compute this only on claim, so the catalogue does not rewrite pending requests or their admission events.
    WITH bonuses AS (
        SELECT lead.request_key, lead.bonus FROM knowledge.mobility_opinion_career_priorities() AS lead
        UNION ALL
        SELECT proof.external_id, 6
        FROM ingestion.source AS source
        JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) =
            (source.key, source.revision)
        JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
            (source.key, source.revision, '')
        JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.batch_id = catalogue.id
        CROSS JOIN LATERAL ingestion.public_observation_by_id(opinion.observation_id) AS proof
        WHERE source.key = 'ethics' AND opinion.publication_format = 'in_extenso'
          AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)',
              'Création / reprise d''entreprise')
    )
    SELECT bonuses.request_key, sum(bonuses.bonus)::integer FROM bonuses GROUP BY bonuses.request_key;
$$;
