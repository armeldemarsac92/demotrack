-- The publication window can close without a write. Keep the next
-- boundary indexed for the two checks around each shared cache read.
CREATE INDEX parliament_proof_expiry ON ingestion.hatvp_parliament_reference (valid_until)
    WHERE valid_until IS NOT NULL;

CREATE VIEW read_model.publication_window AS
    SELECT knowledge.next_declaration_expiry(statement_timestamp()) AS valid_until;
