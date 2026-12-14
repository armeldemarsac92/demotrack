-- Preserve the publisher's spelling independently of a validated matching acronym.
ALTER TABLE ingestion.organization_observation ADD COLUMN published_acronym text;
ALTER TABLE ingestion.position_observation ADD COLUMN IF NOT EXISTS affiliation_identity_role text
    CHECK (affiliation_identity_role IS NULL OR
        (affiliation_identity_role = 'reference' AND organization_key IS NOT NULL AND temporal_status = 'observed_current'));
