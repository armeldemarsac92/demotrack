DROP TRIGGER project_graph_documentary_position_pairs ON knowledge.lobbying_documented_identity_link;

CREATE OR REPLACE FUNCTION knowledge.project_graph_documentary_position_pairs() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    INSERT INTO knowledge.graph_documentary_position_pair (
        canonical_id, alias_id, primary_edge_id, supporting_edge_id, organization_anchor_id, organization_alias_id
    )
    WITH paired AS (
        SELECT proof.canonical_id, proof.alias_id,
               CASE WHEN proof.registry_role_kind = 'registered_management'
                    THEN proof.publisher_position_observation_id ELSE proof.archived_mandate_observation_id END AS primary_observation_id,
               CASE WHEN proof.registry_role_kind = 'registered_management'
                    THEN proof.registry_position_observation_id ELSE proof.former_position_observation_id END AS supporting_observation_id,
               proof.registry_role_kind = 'registered_management' AS registry_management
        FROM inserted_links AS proof
        WHERE proof.registry_role_kind = 'registered_management' OR proof.registry_role_kind IS NULL
    )
    SELECT pair.canonical_id, pair.alias_id, lead.edge_id, support.edge_id,
           CASE WHEN pair.registry_management THEN support.to_id ELSE lead.to_id END,
           CASE WHEN pair.registry_management THEN lead.to_id ELSE support.to_id END
    FROM paired AS pair
    JOIN read_model.graph_edge AS lead ON lead.observation_id = pair.primary_observation_id AND lead.fact_kind = 'position'
    JOIN read_model.graph_edge AS support ON support.observation_id = pair.supporting_observation_id AND support.fact_kind = 'position';
    RETURN NULL;
END;
$$;

-- Reconciliation writes links with DELETE and INSERT. The pair FK clears rows
-- for deleted links. The association and parliamentary matcher still replaces
-- its full input, while the cabinet matcher can replace just its own links.
-- The sources supplying these position edges refresh them before reconciliation
-- in the same transaction, including replays with the same observation IDs.
CREATE TRIGGER project_graph_documentary_position_pairs
AFTER INSERT ON knowledge.lobbying_documented_identity_link
REFERENCING NEW TABLE AS inserted_links
FOR EACH STATEMENT EXECUTE FUNCTION knowledge.project_graph_documentary_position_pairs();

DROP FUNCTION knowledge.refresh_graph_documentary_position_pairs();
