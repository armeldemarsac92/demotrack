-- Estimate the bulk scan at the scale of a DILA edition so the root query can join
-- the proof set in memory instead of probing the identity index for each proof.
CREATE FUNCTION ingestion.public_directory_observation_ids(source_batch uuid)
RETURNS TABLE (id bigint) LANGUAGE sql STABLE STRICT ROWS 10000 AS $$
    SELECT proof.id
    FROM ingestion.public_observation AS proof
    WHERE proof.batch_id = source_batch AND proof.kind IN ('organization', 'relationship')
$$;
