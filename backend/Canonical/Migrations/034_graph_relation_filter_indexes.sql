CREATE INDEX graph_edge_from_type_idx ON read_model.graph_edge (from_id, relationship_type, edge_id);
CREATE INDEX graph_edge_to_type_idx ON read_model.graph_edge (to_id, relationship_type, edge_id);
