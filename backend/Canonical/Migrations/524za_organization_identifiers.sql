-- Search keys are independent of any claim to identity or registration.
CREATE TABLE ingestion.organization_lookup_number (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$'),
    siret text CHECK (siret ~ '^[0-9]{14}$' AND left(siret, 9) = siren)
);

CREATE INDEX organization_lookup_number_siren_idx ON ingestion.organization_lookup_number (siren, observation_id);

CREATE TABLE ingestion.organization_siren_claim (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$'),
    purpose text NOT NULL CHECK (purpose IN ('identity', 'register', 'registration', 'candidate'))
);

CREATE INDEX organization_siren_claim_siren_idx
    ON ingestion.organization_siren_claim (siren, observation_id);

-- The typed lineage is separate from the admitted assertion and its document.
CREATE TABLE ingestion.organization_identifier_origin (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.organization_observation ON DELETE CASCADE,
    original_authority text NOT NULL CHECK (btrim(original_authority) <> ''),
    original_reference text NOT NULL CHECK (btrim(original_reference) <> ''),
    is_original boolean NOT NULL
);

-- A documentary employer claim derives from the admitted identifier pieces.
CREATE TABLE ingestion.biography_identifier_origin (
    role_observation_id bigint NOT NULL,
    document_id bigint NOT NULL,
    original_authority text NOT NULL CHECK (btrim(original_authority) <> ''),
    original_reference text NOT NULL CHECK (btrim(original_reference) <> ''),
    is_original boolean NOT NULL,
    PRIMARY KEY (role_observation_id, document_id),
    FOREIGN KEY (role_observation_id, document_id) REFERENCES ingestion.biography_attachment ON DELETE CASCADE
);
