CREATE OR REPLACE VIEW read_model.current_dated_official_position_fact AS
SELECT pair.*
FROM knowledge.dated_official_position_fact AS pair
WHERE read_model.dated_position_fact_is_public(pair)
  AND (NOT knowledge.official_affiliation_waits_for_registry(pair.alias_id)
       OR read_model.dated_position_has_independent_identity(pair.canonical_id, pair.alias_id))
  AND NOT EXISTS (
      SELECT FROM knowledge.dated_official_position_fact AS competing
      WHERE competing.supporting_observation_id = pair.supporting_observation_id
        -- Reject the same edge before running the expensive public-proof predicates.
        AND CASE WHEN competing.primary_edge_id <> pair.primary_edge_id
                 THEN read_model.dated_position_fact_is_public(competing)
                      OR read_model.dated_position_fact_waits_for_projection(competing)
                 ELSE false END
  );
