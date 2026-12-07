ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration', 'ballot'));

CREATE TABLE ingestion.parliament_ballot_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('ballot') STORED,
    batch_id uuid NOT NULL,
    ballot_number text NOT NULL CHECK (ballot_number <> ''),
    title text NOT NULL CHECK (title <> ''),
    held_on date,
    result text NOT NULL CHECK (result <> ''),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    UNIQUE (batch_id, observation_id)
);

CREATE TABLE ingestion.parliament_vote_observation (
    batch_id uuid NOT NULL,
    ballot_id bigint NOT NULL,
    actor_key text NOT NULL CHECK (actor_key <> ''),
    external_id text NOT NULL CHECK (external_id <> ''),
    position text NOT NULL CHECK (position <> ''),
    mandate_id text,
    by_delegation boolean,
    delegator_key text,
    source_status text,
    reason_code text,
    locator text NOT NULL CHECK (locator <> ''),
    PRIMARY KEY (batch_id, ballot_id, actor_key),
    FOREIGN KEY (batch_id, ballot_id) REFERENCES ingestion.parliament_ballot_observation (batch_id, observation_id)
);
CREATE INDEX parliament_vote_actor_idx
    ON ingestion.parliament_vote_observation (batch_id, actor_key, ballot_id);

CREATE VIEW read_model.parliament_ballot AS
SELECT observation.id AS observation_id, batch.id AS batch_id, batch.source, observation.external_id,
       ballot.ballot_number, ballot.title, ballot.held_on, ballot.result,
       observation.locator, batch.document_id
FROM ingestion.parliament_ballot_observation AS ballot
JOIN ingestion.public_observation AS observation ON observation.id = ballot.observation_id
JOIN ingestion.batch AS batch ON batch.id = ballot.batch_id
JOIN knowledge.source_projection AS active ON active.source = batch.source AND active.revision = batch.revision
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = batch.source AND withdrawal.scope = 'document'
      AND withdrawal.external_id = observation.external_id
);

CREATE VIEW read_model.parliament_vote AS
SELECT vote.*
FROM ingestion.parliament_vote_observation AS vote
CROSS JOIN LATERAL (
    SELECT source
    FROM read_model.parliament_ballot
    WHERE observation_id = vote.ballot_id AND batch_id = vote.batch_id
    LIMIT 1
) AS ballot
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal
    WHERE withdrawal.source = ballot.source AND withdrawal.scope = 'observation'
      AND withdrawal.external_id = vote.external_id
);
