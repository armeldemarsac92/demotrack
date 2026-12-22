CREATE INDEX projected_identity_directory_organizations_idx
    ON read_model.projected_identity (normalized_name COLLATE "C", entity_id)
    WHERE kind = 'organization';
