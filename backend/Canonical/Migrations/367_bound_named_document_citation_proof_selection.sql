CREATE OR REPLACE VIEW knowledge.named_document_citation_candidate AS
WITH citation_pointers AS MATERIALIZED (
    SELECT citing.entity_id, citing.observation_id, citing.source, citing.normalized_name, pointer.reference_id
    FROM read_model.projected_identity AS citing
    JOIN ingestion.observation AS citation ON citation.id = citing.observation_id
    CROSS JOIN LATERAL unnest(citation.document_references) AS pointer(reference_id)
    WHERE citing.kind = 'person' AND citing.source = 'hatvp-mobility-opinions'
      AND starts_with(pointer.reference_id, 'hatvp-mobility-opinion:')
), citation_pairs AS MATERIALIZED (
    -- Bind the published catalogue reference and same-name subject before reading either proof.
    SELECT pointer.entity_id AS citing_id, pointer.observation_id AS citing_observation, referenced.entity_id AS referenced_id,
           referenced.observation_id AS referenced_observation, catalogue.*
    FROM citation_pointers AS pointer
    JOIN LATERAL (
        SELECT catalogue.* FROM knowledge.mobility_opinion_catalogue_reference AS catalogue
        WHERE catalogue.reference_id = pointer.reference_id OFFSET 0
    ) AS catalogue ON true
    JOIN read_model.projected_identity AS referenced ON referenced.source = pointer.source
        AND referenced.source_entity_id = 'hatvp-mobility-opinions:' || catalogue.scope || ':subject'
        AND referenced.normalized_name = pointer.normalized_name
)
SELECT CASE WHEN priority.keep_citing_anchor THEN pair.citing_id ELSE pair.referenced_id END AS claimant_id,
       CASE WHEN priority.keep_citing_anchor THEN pair.referenced_id ELSE pair.citing_id END AS subject_id,
       CASE WHEN priority.keep_citing_anchor THEN pair.citing_observation ELSE pair.referenced_observation END AS claim_observation_id,
       CASE WHEN priority.keep_citing_anchor THEN pair.referenced_observation ELSE pair.citing_observation END AS decision_observation_id,
       pair.reference_id,
       CASE WHEN priority.keep_citing_anchor THEN origin.scope ELSE pair.scope END AS canonical_scope,
       CASE WHEN priority.keep_citing_anchor THEN pair.scope ELSE origin.scope END AS alias_scope
FROM citation_pairs AS pair
JOIN LATERAL read_model.mobility_opinion_subject_proof(pair.citing_observation) AS origin
    ON origin.entity_id = pair.citing_id AND origin.opinion_on > pair.opinion_on
JOIN LATERAL read_model.mobility_opinion_subject_proof(pair.referenced_observation) AS target
    ON (target.entity_id, target.scope, target.reference_id) = (pair.referenced_id, pair.scope, pair.reference_id)
CROSS JOIN LATERAL (VALUES (
    EXISTS (
        SELECT FROM knowledge.identity_publication_link AS existing
        WHERE existing.canonical_id = pair.citing_id AND existing.method <> 'named_document_citation'
          AND read_model.identity_edge_endpoints_are_available(existing.canonical_id, existing.alias_id)
    ) AND NOT EXISTS (
        SELECT FROM knowledge.identity_publication_link AS existing
        WHERE existing.canonical_id = pair.referenced_id AND existing.method <> 'named_document_citation'
          AND read_model.identity_edge_endpoints_are_available(existing.canonical_id, existing.alias_id)
    )
)) AS priority(keep_citing_anchor)
WHERE knowledge.mobility_opinion_reference_is_unique(pair.batch_id, pair.opinion_on, pair.number, pair.scope);
