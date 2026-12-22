-- The restored historical position pairs also need the verified offices
-- to decide which supporting edge is hidden and which one is reachable.
CREATE VIEW read_model.graph_organization_office AS
SELECT DISTINCT link.canonical_id, link.alias_id
FROM knowledge.identity_publication_link link
JOIN knowledge.identity_publication_proof_adapter adapter USING (method)
WHERE adapter.equivalent_organization
  AND read_model.equivalent_organization_anchor(link.alias_id) = link.canonical_id;
