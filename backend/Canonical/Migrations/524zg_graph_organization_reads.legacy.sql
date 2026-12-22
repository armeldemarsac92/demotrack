CREATE VIEW read_model.graph_organization_anchor AS
SELECT id AS requested_id, coalesce(read_model.equivalent_organization_anchor(id),
                                   read_model.documented_graph_organization_anchor(id), id) AS anchor_id
FROM knowledge.identity WHERE kind = 'organization';

CREATE VIEW read_model.graph_organization_consolidated_position AS
SELECT organization_anchor_id AS anchor_id, organization_alias_id AS alias_id, supporting_edge_id
FROM read_model.consolidated_graph_position WHERE NOT organization_position_only;

CREATE VIEW read_model.graph_organization_dated_support AS
SELECT organization_anchor_id AS anchor_id, organization_alias_id AS alias_id, supporting_edge_id
FROM knowledge.dated_official_position_fact
WHERE NOT knowledge.regional_affiliation_retyped(primary_observation_id, supporting_observation_id);

CREATE VIEW read_model.graph_organization_dated_primary AS
SELECT organization_anchor_id AS anchor_id, organization_alias_id AS alias_id, primary_edge_id
FROM read_model.current_dated_official_position_fact;

-- Excerpts need proof that the subject is still public, not the resolved
-- organisation identity. The original resolver always returns that subject
-- if its anchor is unavailable.
CREATE OR REPLACE VIEW read_model.source_excerpt AS
SELECT decision.observation_id, 'decision'::text AS kind, decision.published_on,
       decision.context_locator, decision.excerpt, NULL::text AS filed_at
FROM read_model.nominal_decision decision
WHERE decision.publication_scope <> '' OR EXISTS (
    SELECT FROM read_model.resolve_graph_node(decision.subject_id))
UNION ALL
SELECT interest.observation_id, 'interest'::text, NULL::date,
       NULL::text, interest.issuer_name, interest.filed_value
FROM read_model.interest
UNION ALL
SELECT declaration.observation_id, 'declaration'::text, NULL::date,
       NULL::text, NULL::text, declaration.filed_value
FROM read_model.declaration;
