-- The origin belongs to the assertion, not to the document's publisher.
-- Removing a private value also removes its lineage.
ALTER TABLE ingestion.person_birth_date
    ADD COLUMN original_authority text,
    ADD COLUMN original_reference text,
    ADD COLUMN is_original boolean,
    ADD CONSTRAINT complete_birth_attestation CHECK (
        (original_authority IS NULL AND original_reference IS NULL AND is_original IS NULL)
        OR (original_authority IS NOT NULL AND original_authority <> ''
            AND original_reference IS NOT NULL AND original_reference <> '' AND is_original IS NOT NULL)
    );
