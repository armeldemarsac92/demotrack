-- Only set after the downloaded bytes match the provider's announced size and checksum.
ALTER TABLE ingestion.document
    ADD COLUMN catalog_sha1 text CHECK (catalog_sha1 ~ '^[0-9a-f]{40}$'),
    ADD COLUMN byte_length bigint CHECK (byte_length > 0);
