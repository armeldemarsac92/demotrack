CREATE INDEX observation_public_directory_batch_idx ON ingestion.observation (batch_id)
    WHERE visibility = 'public' AND kind IN ('organization', 'relationship');
