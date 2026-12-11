ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration',
                        'ballot', 'public_contract', 'amendment', 'lobbying_exercise', 'lobbying_activity',
                        'lobbying_client', 'ethics_opinion', 'recusal'));

CREATE TABLE ingestion.ethics_opinion_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('ethics_opinion') STORED,
    batch_id uuid NOT NULL,
    opinion_number text NOT NULL CHECK (opinion_number <> ''),
    opinion_on date NOT NULL,
    category text NOT NULL CHECK (category <> ''),
    outcome text,
    reference_url text NOT NULL CHECK (reference_url <> ''),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE
);

CREATE TABLE ingestion.recusal_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('recusal') STORED,
    batch_id uuid NOT NULL,
    act_number text NOT NULL CHECK (act_number <> ''),
    role text NOT NULL CHECK (role <> ''),
    signed_on date NOT NULL,
    effective_on date,
    scope text,
    transfer_to text,
    excerpt text,
    reference_url text NOT NULL CHECK (reference_url <> ''),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE,
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id) ON DELETE CASCADE
);

CREATE VIEW read_model.prevention_proof AS
SELECT proof.id, proof.external_id, proof.kind, proof.locator, proof.assertion_kind, proof.document_references,
       batch.source, batch.document_id
FROM ingestion.source AS accepted
JOIN knowledge.source_projection AS published
    ON (published.source, published.revision) = (accepted.key, accepted.revision)
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
JOIN ingestion.public_observation AS proof ON proof.batch_id = batch.id
WHERE batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND ((batch.source = 'ethics' AND proof.kind = 'ethics_opinion')
       OR (batch.source IN ('recusals', 'recusals-stock') AND proof.kind = 'recusal'));
