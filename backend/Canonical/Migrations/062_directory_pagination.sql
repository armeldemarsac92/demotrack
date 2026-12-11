CREATE INDEX projected_identity_directory_people_idx
    ON read_model.projected_identity (normalized_name COLLATE "C", entity_id)
    WHERE kind = 'person';

CREATE INDEX projected_identity_directory_dila_idx
    ON read_model.projected_identity (normalized_name COLLATE "C", entity_id)
    WHERE kind = 'organization' AND source = 'dila';
