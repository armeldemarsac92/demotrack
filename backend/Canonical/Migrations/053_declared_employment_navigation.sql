CREATE OR REPLACE VIEW read_model.declared_parliamentary_employment AS
SELECT employment.observation_id, employment.person_id, employment.employer_person_id, employment.employer_observation_id,
       employment.employer_position_observation_id, employment.employer_organization_id, employment.chamber,
       employment.started_on, employment.started_precision, employment.ended_on, employment.ended_precision
FROM read_model.projected_declared_parliamentary_employment AS employment
JOIN ingestion.person_observation AS actor ON actor.observation_id = employment.employer_observation_id
WHERE NOT EXISTS (
    -- Check actor aliases separately from the source record of the precise official proof.
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = ANY(CASE employment.chamber WHEN 'senat' THEN ARRAY['senat', 'senat-votes']
          ELSE ARRAY['assemblee', 'assemblee-archives', 'assemblee-votes'] END)
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (actor.source_entity_id, split_part(actor.source_entity_id, ':', 3),
          'canonical:person:' || actor.source_entity_id)
) AND NOT EXISTS (
    -- A pending edition may replace a proof or introduce another parliamentary employer with the same name.
    SELECT FROM ingestion.source AS accepted
    LEFT JOIN knowledge.source_projection AS published ON published.source = accepted.key
    WHERE accepted.key IN ('hatvp', 'assemblee', 'assemblee-archives', 'senat')
      AND accepted.revision <> coalesce(published.revision, 0)
) AND NOT EXISTS (
    SELECT FROM unnest(ARRAY[employment.observation_id, employment.person_observation_id,
        employment.declaration_observation_id, employment.employer_organization_observation_id,
        employment.employer_observation_id, employment.canonical_employer_observation_id,
        employment.employer_position_observation_id, employment.chamber_observation_id]) AS proof(id)
    LEFT JOIN LATERAL (
        SELECT id FROM ingestion.public_observation AS visible WHERE visible.id = proof.id LIMIT 1
    ) AS visible ON true
    WHERE visible.id IS NULL
) AND NOT EXISTS (
    -- An independently verified legal identity contradicts the interpretation of a personal employer.
    SELECT FROM read_model.projected_position AS organization_role
    JOIN ingestion.bodacc_mandate_check AS candidate ON candidate.position_observation_id = organization_role.observation_id
        AND candidate.outcome = 'confirmed'
    CROSS JOIN LATERAL (
        SELECT 1 FROM ingestion.verified_bodacc_mandate AS verified
        WHERE (verified.position_observation_id, verified.batch_id) = (candidate.position_observation_id, candidate.batch_id)
          AND verified.organization_id = employment.employer_organization_id LIMIT 1
    ) AS verified
    WHERE organization_role.organization_id = employment.employer_organization_id
);

CREATE FUNCTION read_model.refresh_declared_employment_graph_keys() RETURNS void
LANGUAGE sql AS $$
    -- Reserve keys on the HATVP projection. A parliamentary refresh can resolve an
    -- additional employer without writing to the HATVP source while holding the cross-source lock.
    INSERT INTO knowledge.graph_edge_key (source, fact_kind, external_id, relationship_type)
    SELECT 'hatvp', 'position', position.external_id, 'DECLARED_EMPLOYED_BY'
    FROM read_model.projected_position AS position
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    WHERE position.source = 'hatvp' AND detail.position_kind = 'professional'
      AND position.organization_id IS NOT NULL AND detail.effective_from IS NOT NULL AND detail.effective_to IS NOT NULL
    ON CONFLICT (source, fact_kind, external_id, relationship_type) DO NOTHING;
$$;

ALTER FUNCTION read_model.refresh_graph_edges(text) RENAME TO refresh_source_graph_edges;

CREATE FUNCTION read_model.refresh_graph_edges(source_key text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM read_model.refresh_source_graph_edges(source_key);
    IF source_key = 'hatvp' THEN
        PERFORM read_model.refresh_declared_employment_graph_keys();
    END IF;
END;
$$;

CREATE VIEW read_model.declared_employment_graph_edge AS
SELECT key.edge_id, employment.person_id AS from_id, employment.employer_person_id AS to_id,
       key.relationship_type, key.fact_kind, employment.observation_id, position.source, position.revision,
       detail.title, employment.started_on AS effective_from, employment.ended_on AS effective_to,
       employment.started_precision AS effective_from_precision, employment.ended_precision AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, position.document_id
FROM read_model.declared_parliamentary_employment AS employment
JOIN read_model.projected_position AS position ON position.observation_id = employment.observation_id AND position.source = 'hatvp'
JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
JOIN ingestion.observation AS proof ON proof.id = position.observation_id AND proof.assertion_kind = 'declaration'
JOIN knowledge.graph_edge_key AS key ON (key.source, key.fact_kind, key.external_id, key.relationship_type) =
    (position.source, 'position', position.external_id, 'DECLARED_EMPLOYED_BY');

SELECT read_model.refresh_declared_employment_graph_keys()
FROM (SELECT key FROM ingestion.source WHERE key = 'hatvp' FOR NO KEY UPDATE) AS source;
