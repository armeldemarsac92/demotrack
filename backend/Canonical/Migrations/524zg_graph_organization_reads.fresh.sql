-- A missing publication key cannot have a visible equivalence. Avoid
-- expanding the proofs of unrelated registers at every graph neighbor.
CREATE VIEW read_model.graph_organization_anchor AS
SELECT i.id AS requested_id, coalesce(read_model.equivalent_organization_anchor(eligible.alias_id), i.id) AS anchor_id
FROM knowledge.identity i
LEFT JOIN LATERAL (
    SELECT alias_id FROM knowledge.confirmed_identity_pair WHERE alias_id = i.id
    UNION ALL SELECT alias_id FROM knowledge.legal_unit_profile WHERE alias_id = i.id
    LIMIT 1
) eligible ON true
WHERE i.kind = 'organization';

-- Restored databases retain historical position consolidations. The
-- new schema has no such pairs.
CREATE VIEW read_model.graph_organization_consolidated_position AS
SELECT NULL::uuid AS anchor_id, NULL::uuid AS alias_id, NULL::bigint AS supporting_edge_id WHERE false;

CREATE VIEW read_model.graph_organization_dated_support AS
SELECT NULL::uuid AS anchor_id, NULL::uuid AS alias_id, NULL::bigint AS supporting_edge_id WHERE false;

CREATE VIEW read_model.graph_organization_dated_primary AS
SELECT NULL::uuid AS anchor_id, NULL::uuid AS alias_id, NULL::bigint AS primary_edge_id WHERE false;
