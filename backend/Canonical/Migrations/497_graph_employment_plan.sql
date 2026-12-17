-- The key, incident edge and evidence share one plan within the same connection.
-- No data is retained. Every call still checks the current statement snapshot.
CREATE FUNCTION read_model.graph_employments()
RETURNS SETOF read_model.declared_parliamentary_employment
LANGUAGE plpgsql STABLE AS $$
BEGIN
    RETURN QUERY TABLE read_model.declared_parliamentary_employment;
END;
$$;

CREATE OR REPLACE VIEW read_model.declared_employment_graph_edge AS
SELECT key.edge_id, employment.person_id AS from_id, employment.employer_person_id AS to_id,
       key.relationship_type, key.fact_kind, employment.observation_id, batch.source, batch.revision,
       detail.title, employment.started_on AS effective_from, employment.ended_on AS effective_to,
       employment.started_precision AS effective_from_precision, employment.ended_precision AS effective_to_precision,
       proof.observed_on, proof.assertion_kind, proof.locator, proof.document_id
FROM read_model.graph_employments() AS employment
JOIN ingestion.position_observation AS detail ON detail.observation_id = employment.observation_id
JOIN ingestion.batch AS batch ON batch.id = detail.batch_id AND batch.source = 'hatvp'
CROSS JOIN LATERAL (
    SELECT external_id, observed_on, assertion_kind, locator, document_id
    FROM read_model.graph_proof_document
    WHERE id = employment.observation_id AND assertion_kind = 'declaration'
    LIMIT 1
) AS proof
JOIN knowledge.graph_edge_key AS key
    ON (key.source, key.fact_kind, key.external_id, key.relationship_type, key.publication_scope)
       = (batch.source, 'position', proof.external_id, 'DECLARED_EMPLOYED_BY', batch.publication_scope);
