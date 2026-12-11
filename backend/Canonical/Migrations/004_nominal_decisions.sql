ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check;
ALTER TABLE ingestion.observation
    ADD CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision'));

ALTER TABLE ingestion.batch ADD COLUMN coverage_start date, ADD COLUMN coverage_end date,
    ADD CHECK ((coverage_start IS NULL AND coverage_end IS NULL)
            OR (coverage_start IS NOT NULL AND coverage_end IS NOT NULL AND coverage_start <= coverage_end));

CREATE TABLE ingestion.nominal_decision_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('nominal_decision') STORED,
    batch_id uuid NOT NULL,
    person_key text NOT NULL,
    decision_kind text NOT NULL,
    text_id text NOT NULL CHECK (text_id <> ''),
    article_id text NOT NULL,
    title text NOT NULL,
    excerpt text NOT NULL CHECK (excerpt <> ''),
    published_on date NOT NULL,
    signed_on date,
    effective_on date,
    context_locator text,
    context_excerpt text,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind),
    FOREIGN KEY (observation_id, batch_id) REFERENCES ingestion.observation (id, batch_id),
    FOREIGN KEY (batch_id, person_key) REFERENCES ingestion.person_observation (batch_id, source_entity_id)
);

CREATE INDEX nominal_decision_batch_idx ON ingestion.nominal_decision_observation (batch_id);

CREATE TABLE ingestion.observation_reference (
    observation_id bigint NOT NULL REFERENCES ingestion.observation (id),
    reference_id text NOT NULL CHECK (reference_id <> ''),
    PRIMARY KEY (observation_id, reference_id)
);

CREATE TABLE knowledge.nominal_decision (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.nominal_decision_observation (observation_id),
    subject_id uuid NOT NULL REFERENCES knowledge.identity (id)
);

CREATE TABLE read_model.projected_nominal_decision (
    observation_id bigint PRIMARY KEY REFERENCES knowledge.nominal_decision (observation_id),
    subject_id uuid NOT NULL REFERENCES knowledge.identity (id),
    normalized_name text NOT NULL,
    text_id text NOT NULL,
    article_id text NOT NULL,
    document_id bigint NOT NULL REFERENCES ingestion.document (id),
    document_key text NOT NULL,
    source_record_id text NOT NULL,
    external_id text NOT NULL,
    source text NOT NULL,
    revision bigint NOT NULL
);

CREATE INDEX projected_nominal_decision_source_idx ON read_model.projected_nominal_decision (source);
CREATE INDEX projected_nominal_decision_subject_idx ON read_model.projected_nominal_decision (subject_id, observation_id);
CREATE INDEX projected_nominal_decision_text_idx ON read_model.projected_nominal_decision (text_id, normalized_name);
CREATE INDEX projected_nominal_decision_article_idx ON read_model.projected_nominal_decision (article_id, normalized_name);

CREATE VIEW read_model.nominal_decision AS
SELECT projected.*, decision.decision_kind, decision.title, decision.excerpt, decision.published_on,
       decision.signed_on, decision.effective_on, decision.context_locator, decision.context_excerpt,
       observation.locator, subject.display_name AS subject_name
FROM read_model.projected_nominal_decision AS projected
JOIN ingestion.nominal_decision_observation AS decision ON decision.observation_id = projected.observation_id
JOIN ingestion.public_observation AS observation ON observation.id = projected.observation_id
JOIN read_model.identity AS subject ON subject.entity_id = projected.subject_id;

CREATE TABLE knowledge.identity_reference_claim (
    observation_id bigint NOT NULL REFERENCES knowledge.position (observation_id),
    reference_id text NOT NULL,
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    normalized_name text NOT NULL,
    source text NOT NULL REFERENCES ingestion.source (key),
    PRIMARY KEY (observation_id, reference_id)
);

CREATE INDEX identity_reference_claim_lookup_idx
    ON knowledge.identity_reference_claim (reference_id, normalized_name);
CREATE INDEX identity_reference_claim_claimant_idx ON knowledge.identity_reference_claim (claimant_id);
CREATE INDEX identity_reference_claim_source_idx ON knowledge.identity_reference_claim (source);

CREATE TABLE knowledge.identity_candidate (
    claim_observation_id bigint NOT NULL REFERENCES knowledge.position (observation_id),
    decision_observation_id bigint NOT NULL REFERENCES knowledge.nominal_decision (observation_id),
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    subject_id uuid NOT NULL REFERENCES knowledge.identity (id),
    reference_id text NOT NULL,
    rule_version integer NOT NULL,
    state text NOT NULL CHECK (state IN ('eligible', 'confirmed', 'ambiguous', 'contradicted', 'superseded')),
    evaluated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (claim_observation_id, decision_observation_id, rule_version),
    CHECK (claimant_id <> subject_id)
);

CREATE INDEX identity_candidate_claimant_idx ON knowledge.identity_candidate (claimant_id, state, subject_id);
CREATE INDEX identity_candidate_subject_idx ON knowledge.identity_candidate (subject_id, state, claimant_id);
CREATE INDEX identity_candidate_ref_idx ON knowledge.identity_candidate (reference_id);

CREATE VIEW read_model.identity_link AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, candidate.reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN ingestion.public_observation AS claim ON claim.id = candidate.claim_observation_id
JOIN ingestion.public_observation AS act ON act.id = candidate.decision_observation_id
JOIN read_model.projected_position AS assignment ON assignment.observation_id = claim.id
JOIN read_model.nominal_decision AS decision ON decision.observation_id = act.id
JOIN read_model.identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.identity AS organization ON organization.entity_id = assignment.organization_id
WHERE candidate.state = 'confirmed';
