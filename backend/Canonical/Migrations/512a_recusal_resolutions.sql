CREATE OR REPLACE VIEW read_model.lobbying_registrant AS
SELECT identity.entity_id AS organization_id, identity.source_entity_id AS organization_key,
       batch.id AS batch_id, batch.source, batch.revision, batch.document_id
FROM knowledge.source_projection AS published
JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (published.source, published.revision)
JOIN read_model.projected_identity AS identity
    ON (identity.source, identity.revision, identity.document_id) = (batch.source, batch.revision, batch.document_id)
JOIN ingestion.organization_observation organization ON organization.observation_id = identity.observation_id
CROSS JOIN LATERAL (
    SELECT 1 FROM ingestion.public_observation WHERE id = identity.observation_id AND batch_id = batch.id LIMIT 1
) AS visible
WHERE organization.organization_kind = 'registered_interest_organization' AND batch.publication_scope = '' AND batch.publication_mode = 'snapshot'
  AND identity.kind = 'organization'
  AND NOT EXISTS (SELECT FROM knowledge.superseded_edition stale
                  WHERE (stale.source, stale.revision) = (published.source, published.revision));

-- An old identifier that already effected a withdrawal stays effective during the upgrade.
INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id)
SELECT alias.observation_id, alias.scope, alias.external_id
FROM ingestion.recusal_reference_alias alias
JOIN ingestion.observation observed ON observed.id = alias.observation_id
JOIN ingestion.batch b ON b.id = observed.batch_id
JOIN ingestion.withdrawal w ON (w.source, w.scope, w.external_id) = (b.source, alias.scope, alias.external_id)
ON CONFLICT DO NOTHING;

CREATE TABLE knowledge.recusal_resolution (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    measure_id text NOT NULL,
    representative bigint NOT NULL REFERENCES ingestion.recusal_observation(observation_id),
    office_proof bigint NOT NULL REFERENCES ingestion.recusal_observation(observation_id),
    proof_ids bigint[] NOT NULL CHECK (representative = ANY(proof_ids) AND office_proof = ANY(proof_ids)),
    disputed boolean NOT NULL,
    decided_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    retired_at timestamptz
);
CREATE UNIQUE INDEX current_recusal_measure ON knowledge.recusal_resolution(measure_id) WHERE retired_at IS NULL;

-- An article may be withdrawn before its first admission. Its membership receipt
-- can still attest a withdrawal key, never a public decision.
CREATE TABLE knowledge.recusal_alias_evidence (
    resolution_id bigint REFERENCES knowledge.recusal_resolution(id),
    observation_id bigint NOT NULL REFERENCES ingestion.recusal_observation(observation_id),
    witness_batch_id uuid NOT NULL,
    act_number text NOT NULL,
    scope text NOT NULL CHECK (scope IN ('observation','document')),
    external_id text NOT NULL,
    FOREIGN KEY (witness_batch_id, act_number) REFERENCES ingestion.recusal_edition_member(batch_id, act_number),
    UNIQUE NULLS NOT DISTINCT (observation_id, scope, external_id, witness_batch_id, resolution_id)
);

CREATE OR REPLACE VIEW ingestion.recusal_reference_alias AS
SELECT evidence.observation_id, evidence.scope, evidence.external_id
FROM knowledge.recusal_alias_evidence evidence
LEFT JOIN knowledge.recusal_resolution decision ON decision.id = evidence.resolution_id
WHERE decision.retired_at IS NULL OR EXISTS (
    SELECT FROM ingestion.observation observed
    JOIN ingestion.batch batch ON batch.id = observed.batch_id
    JOIN ingestion.withdrawal w ON (w.source, w.scope, w.external_id) =
        (batch.source, evidence.scope, evidence.external_id)
    WHERE observed.id = evidence.observation_id AND w.recorded_at <= decision.retired_at
);

CREATE TABLE operations.recusal_recovery (pending boolean PRIMARY KEY);
INSERT INTO operations.recusal_recovery VALUES (true);

-- Recheck visibility even if a withdrawal was recorded directly before a repair.
CREATE VIEW read_model.resolved_recusal AS
SELECT d.measure_id, d.representative, d.office_proof, d.proof_ids, d.disputed
FROM knowledge.recusal_resolution d
WHERE d.retired_at IS NULL AND NOT EXISTS (
    SELECT FROM unnest(d.proof_ids) AS support(id)
    WHERE support.id NOT IN (SELECT id FROM read_model.prevention_proof WHERE kind = 'recusal')
);
