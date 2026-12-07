CREATE TABLE ingestion.senat_agas_edition (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id),
    pages integer NOT NULL CHECK (pages > 0),
    alphabetical_url text NOT NULL,
    alphabetical_sha256 text NOT NULL CHECK (alphabetical_sha256 ~ '^[0-9a-f]{64}$'),
    directory_url text NOT NULL,
    directory_sha256 text NOT NULL CHECK (directory_sha256 ~ '^[0-9a-f]{64}$'),
    senate_batch_id uuid NOT NULL REFERENCES ingestion.batch (id),
    senate_export_sha256 text NOT NULL CHECK (senate_export_sha256 ~ '^[0-9a-f]{64}$')
);

CREATE TABLE ingestion.senat_agas_candidate (
    occurrence_id text PRIMARY KEY,
    batch_id uuid NOT NULL REFERENCES ingestion.senat_agas_edition (batch_id),
    withdrawal_key text NOT NULL,
    senator_matricule text NOT NULL CHECK (senator_matricule ~ '^[0-9]{5}[A-Z]$'),
    display_name text CHECK (display_name <> ''),
    pdf_locator text NOT NULL CHECK (pdf_locator <> ''),
    directory_locator text NOT NULL CHECK (directory_locator <> ''),
    actor_locator text NOT NULL CHECK (actor_locator <> ''),
    mandate_locator text NOT NULL CHECK (mandate_locator <> ''),
    actor_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    mandate_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    chamber_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    UNIQUE (batch_id, pdf_locator)
);

CREATE INDEX senat_agas_candidate_withdrawal_idx ON ingestion.senat_agas_candidate (withdrawal_key);
CREATE INDEX senat_agas_candidate_edition_idx ON ingestion.senat_agas_candidate (batch_id, senator_matricule, withdrawal_key);
CREATE INDEX senat_agas_candidate_named_idx ON ingestion.senat_agas_candidate (batch_id) WHERE display_name IS NOT NULL;

CREATE VIEW ingestion.current_senat_agas_candidate AS
SELECT candidate.*, document.published_on AS edition
FROM ingestion.senat_agas_candidate AS candidate
JOIN ingestion.senat_agas_edition AS edition ON edition.batch_id = candidate.batch_id
JOIN ingestion.batch AS batch ON batch.id = candidate.batch_id AND batch.source = 'senat-agas'
JOIN ingestion.source AS active ON (active.key, active.revision) = (batch.source, batch.revision)
JOIN ingestion.document AS document ON document.id = batch.document_id
JOIN ingestion.batch AS senate ON senate.id = edition.senate_batch_id AND senate.source = 'senat'
JOIN ingestion.source AS senate_active ON (senate_active.key, senate_active.revision) = (senate.source, senate.revision)
JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (senate.source, senate.revision)
JOIN ingestion.public_observation AS actor ON actor.id = candidate.actor_observation_id
JOIN ingestion.public_observation AS mandate ON mandate.id = candidate.mandate_observation_id
JOIN ingestion.public_observation AS chamber ON chamber.id = candidate.chamber_observation_id
WHERE candidate.display_name IS NOT NULL;
