CREATE TABLE ingestion.legal_unit_watermark (
    siren text PRIMARY KEY CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    observed_at timestamptz NOT NULL,
    sha256 text NOT NULL CHECK (sha256 ~ '^[0-9a-f]{64}$')
);

INSERT INTO ingestion.legal_unit_watermark (siren, observed_at, sha256)
SELECT scope.scope, document.collected_at, document.sha256
FROM ingestion.source_scope AS scope
JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
    = (scope.source, scope.scope, scope.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE scope.source = 'entreprises';
