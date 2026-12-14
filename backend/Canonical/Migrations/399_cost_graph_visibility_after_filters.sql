-- Checking the publication and both endpoints is more expensive than
-- testing the relation type or looking up the neighbor kind by its key.
ALTER FUNCTION read_model.ordinary_graph_edge_is_public(read_model.graph_edge) COST 5000;
