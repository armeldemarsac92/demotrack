-- Avoid recompiling the public proof predicates on every directory page.
ALTER FUNCTION ingestion.public_directory_observation_ids(uuid) SET jit = off;
