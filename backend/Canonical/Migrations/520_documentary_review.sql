CREATE FUNCTION ingestion.edition_is_withdrawn(text,text,text,text,text,text[]) RETURNS boolean
LANGUAGE sql STABLE AS $$
    SELECT EXISTS (SELECT FROM ingestion.withdrawal
        WHERE source = $1 AND scope = 'document'
          AND external_id = ANY(ingestion.edition_keys($1,$2,$3,$4,$5) || $6))
$$;

INSERT INTO ingestion.source (key) VALUES ('cada'), ('wikidata') ON CONFLICT DO NOTHING;
ALTER TABLE ingestion.batch ADD COLUMN IF NOT EXISTS provider_revision bigint CHECK (provider_revision > 0);

DO $schema$
DECLARE
    existing text;
BEGIN
    SELECT pg_get_expr(conbin, conrelid) INTO existing FROM pg_constraint
    WHERE conrelid = 'ingestion.observation'::regclass AND conname = 'observation_kind_check';
    ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check;
    EXECUTE format('ALTER TABLE ingestion.observation ADD CONSTRAINT observation_kind_check CHECK ((%s) OR kind IN (%L, %L, %L))',
        existing, 'wikidata_claim', 'administrative_document', 'administrative_assertion');
    IF NOT EXISTS (SELECT FROM pg_constraint WHERE conrelid = 'ingestion.observation'::regclass
                   AND conname = 'documentary_review_restricted') THEN
        ALTER TABLE ingestion.observation ADD CONSTRAINT documentary_review_restricted CHECK (
            visibility = 'restricted' OR kind NOT IN ('wikidata_claim', 'administrative_document', 'administrative_assertion'));
    END IF;
END $schema$;

CREATE TABLE IF NOT EXISTS ingestion.wikidata_claim_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('wikidata_claim') STORED,
    qid text NOT NULL CHECK (qid ~ '^Q[1-9][0-9]*$'),
    property text NOT NULL CHECK (property IN ('P39', 'P108', 'P106', 'P69', 'P512')),
    value_qid text NOT NULL CHECK (value_qid ~ '^Q[1-9][0-9]*$'),
    rank text NOT NULL CHECK (rank IN ('normal', 'preferred', 'deprecated')),
    biography_id text NOT NULL CHECK (biography_id <> ''),
    biography_url text NOT NULL CHECK (starts_with(biography_url, 'https://')),
    starts_at jsonb NOT NULL CHECK (jsonb_typeof(starts_at) = 'array'),
    ends_at jsonb NOT NULL CHECK (jsonb_typeof(ends_at) = 'array'),
    degrees text[] NOT NULL,
    claim_references jsonb NOT NULL CHECK (jsonb_typeof(claim_references) = 'array'),
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS ingestion.administrative_document_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('administrative_document') STORED,
    origin text NOT NULL CHECK (origin IN ('cada_communication', 'official_publication')),
    document_kind text NOT NULL CHECK (document_kind IN
        ('organisation_chart', 'officials_list', 'job_description', 'signature_delegation', 'professional_notice')),
    communicated_at text,
    updated_at text,
    published_at text,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS ingestion.administrative_assertion_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('administrative_assertion') STORED,
    role text NOT NULL CHECK (role <> ''),
    organization text NOT NULL CHECK (organization <> ''),
    given_name text,
    family_name text,
    source_person_reference text,
    scope text,
    starts_at text,
    ends_at text,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
);

-- Preserve existing scoped private editions and their event receipts on a restored installation.
UPDATE ingestion.batch SET publication_mode = 'private_facts'
WHERE source IN ('wikidata', 'cada') AND publication_scope <> '' AND publication_mode IN ('snapshot', 'incremental')
  AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = batch.id AND visibility <> 'restricted');

-- Carry the former content-specific assertion key to its stable identifier.
INSERT INTO ingestion.withdrawal (source, scope, external_id)
SELECT source, scope, regexp_replace(external_id, '^(cada:[a-f0-9]{64}):[a-f0-9]{64}:(.{1,120})$', '\1:assertion:\2')
FROM ingestion.withdrawal WHERE source = 'cada' AND scope = 'observation'
  AND external_id ~ '^(cada:[a-f0-9]{64}):[a-f0-9]{64}:(.{1,120})$'
ON CONFLICT DO NOTHING;

-- A reference binds a whole private capture to one official notice, including captures with no assertions.
CREATE TABLE ingestion.review_notice (
    batch_id uuid PRIMARY KEY REFERENCES ingestion.batch (id) ON DELETE CASCADE,
    source text NOT NULL REFERENCES ingestion.source (key),
    person_key text NOT NULL CHECK (person_key <> ''),
    url text NOT NULL CHECK (starts_with(url, 'https://'))
);

-- Earlier selections stored a local identifier instead of the full key on the notice.
INSERT INTO ingestion.review_notice (batch_id, source, person_key, url)
SELECT proof.batch_id, 'biographies', 'biographies:person:' || min(claim.biography_id), min(claim.biography_url)
FROM ingestion.wikidata_claim_observation claim
JOIN ingestion.observation proof ON proof.id = claim.observation_id
GROUP BY proof.batch_id
HAVING count(DISTINCT (claim.biography_id, claim.biography_url)) = 1;

-- An edition number with incompatible contents cannot settle a review.
CREATE TABLE ingestion.review_edition_conflict (
    source text NOT NULL REFERENCES ingestion.source (key),
    scope text NOT NULL,
    provider_revision bigint NOT NULL CHECK (provider_revision > 0),
    first_sha256 text NOT NULL,
    second_sha256 text NOT NULL,
    original_key text NOT NULL,
    incoming_key text NOT NULL,
    recorded_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    PRIMARY KEY (source, scope, provider_revision, first_sha256, second_sha256),
    CHECK (first_sha256 <> second_sha256)
);

-- The registration authority's restriction is scoped to its own receipts.
CREATE VIEW ingestion.eligible_registry_review AS
SELECT evidence.id
FROM ingestion.observation evidence
JOIN ingestion.batch capture ON capture.id = evidence.batch_id
JOIN ingestion.document doc ON doc.id = capture.document_id
WHERE capture.source = 'inpi' AND capture.publication_mode = 'private_facts'
  AND evidence.kind IN ('registry_unit', 'registry_mandate')
  AND ingestion.rne_scope_is_eligible(capture.publication_scope)
  AND NOT ingestion.rne_document_is_withdrawn(capture.publication_scope, doc.external_id, doc.url,
      doc.sha256, doc.provider_updated_at)
  AND (evidence.kind = 'registry_unit' OR EXISTS (
      SELECT FROM ingestion.registry_mandate_observation holder
      WHERE holder.observation_id = evidence.id AND ingestion.rne_holder_is_eligible(holder.holder_siren)
  ));

-- A proposal must have a current independently published role and its official notice.
CREATE OR REPLACE FUNCTION ingestion.official_notice_is_public(person_key text, official_url text, notice_source text)
RETURNS boolean LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM read_model.identity AS person
        JOIN ingestion.observation AS observed ON observed.id = person.observation_id
        JOIN ingestion.batch AS batch ON batch.id = observed.batch_id
        JOIN knowledge.published_revision AS published ON (published.source, published.scope, published.revision)
            = (batch.source, batch.publication_scope, batch.revision) AND published.visible
        JOIN ingestion.source AS source ON source.key = batch.source
        LEFT JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope) = (batch.source, batch.publication_scope)
        LEFT JOIN ingestion.observation_document AS person_link ON person_link.observation_id = person.observation_id
        JOIN ingestion.document AS notice ON (notice.source, notice.id) = (batch.source, coalesce(person_link.document_id, person.document_id))
        JOIN read_model.position AS position ON (position.source, position.revision, position.person_id)
            = (batch.source, batch.revision, person.entity_id) AND position.assertion_kind = 'official_record'
        LEFT JOIN ingestion.observation_document AS role_link ON role_link.observation_id = position.observation_id
        WHERE person.source = $3 AND person.kind = 'person' AND person.source_entity_id = $1 AND notice.url = $2
          AND coalesce(role_link.document_id, position.document_id) = notice.id
          AND batch.revision = CASE WHEN batch.publication_scope = '' THEN source.revision ELSE accepted.revision END
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = notice.id)
    );
$$;

CREATE VIEW ingestion.open_review_conflict AS
SELECT c.source, c.scope, c.provider_revision
FROM ingestion.review_edition_conflict c
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal w
    WHERE w.source = c.source AND w.scope = 'document'
      AND w.external_id IN (c.first_sha256,c.second_sha256,c.original_key,c.incoming_key)
);

-- Historical and active private receipts share the same withdrawal keys.
CREATE VIEW ingestion.withdrawn_review_observation AS
SELECT observation.id, batch.source
FROM ingestion.batch AS batch
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.visibility = 'restricted'
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE batch.publication_mode = 'private_facts'
  AND (EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id)
    OR EXISTS (
        SELECT FROM ingestion.withdrawal AS withdrawn WHERE withdrawn.source = batch.source
          AND ((withdrawn.scope = 'document' AND withdrawn.external_id IN
              (document.external_id, document.url, document.sha256, batch.publication_scope))
            OR (withdrawn.scope = 'observation' AND withdrawn.external_id IN (observation.external_id, observation.source_record_id)))
    ) OR EXISTS (
        SELECT FROM ingestion.observation_withdrawal_key AS alias
        JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
            (batch.source, alias.scope, alias.external_id)
        WHERE alias.observation_id = observation.id
    ));

-- The receipt remains auditable after withdrawal. The transcription and
-- the locator that may quote it must disappear together on every edition.
CREATE FUNCTION ingestion.redact_administrative_assertions(text) RETURNS void
LANGUAGE sql AS $$
    WITH removed AS (
        DELETE FROM ingestion.administrative_assertion_observation item
        USING ingestion.withdrawn_review_observation withdrawn
        WHERE withdrawn.id = item.observation_id AND withdrawn.source = $1
        RETURNING item.observation_id
    )
    UPDATE ingestion.observation proof SET locator = 'Retiré'
    FROM removed WHERE proof.id = removed.observation_id
$$;

SELECT ingestion.redact_administrative_assertions(source)
FROM (SELECT DISTINCT batch.source FROM ingestion.administrative_assertion_observation item
      JOIN ingestion.observation proof ON proof.id = item.observation_id
      JOIN ingestion.batch batch ON batch.id = proof.batch_id) sources;

CREATE FUNCTION ingestion.redact_review_withdrawals() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM ingestion.redact_administrative_assertions(source)
    FROM (SELECT DISTINCT source FROM requested) sources;
    RETURN NULL;
END;
$$;

CREATE TRIGGER redact_review_withdrawals
AFTER INSERT ON ingestion.withdrawal
REFERENCING NEW TABLE AS requested
FOR EACH STATEMENT EXECUTE FUNCTION ingestion.redact_review_withdrawals();

CREATE OR REPLACE VIEW ingestion.current_documentary_review AS
WITH visible_notices AS MATERIALIZED (
    SELECT anchor.batch_id
    FROM ingestion.review_notice anchor
    JOIN ingestion.batch capture ON capture.id = anchor.batch_id
    JOIN ingestion.source_scope accepted ON (accepted.source, accepted.scope, accepted.revision)
        = (capture.source, capture.publication_scope, capture.revision)
    WHERE ingestion.official_notice_is_public(anchor.person_key, anchor.url, anchor.source)
)
SELECT observation.id, batch.source, batch.publication_scope, batch.revision, observation.kind,
       observation.external_id, observation.source_record_id, observation.locator,
       observation.assertion_kind, observation.observed_on, batch.provider_revision,
       document.external_id AS document_key, document.title AS document, document.producer,
       document.url, document.license,
       CASE WHEN batch.publication_mode = 'private_facts' THEN split_part(document.version, ':capture:', 1) ELSE document.version END AS version,
       document.sha256, document.collected_at, document.published_on
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS projected USING (source, scope, revision)
JOIN ingestion.batch AS batch
    ON (batch.source, batch.publication_scope, batch.revision) = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.visibility = 'restricted'
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE batch.publication_mode = 'private_facts'
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_review_observation WHERE id = observation.id)
  AND NOT EXISTS (
    SELECT FROM ingestion.open_review_conflict conflict
    WHERE (conflict.source, conflict.scope, conflict.provider_revision) =
          (batch.source, batch.publication_scope, batch.provider_revision)
  )
  AND CASE observation.kind
    WHEN 'administrative_document' THEN EXISTS (
        SELECT FROM ingestion.administrative_document_observation item WHERE item.observation_id = observation.id)
    WHEN 'administrative_assertion' THEN EXISTS (
        SELECT FROM ingestion.administrative_assertion_observation item WHERE item.observation_id = observation.id)
    WHEN 'wikidata_claim' THEN EXISTS (
        SELECT FROM visible_notices WHERE batch_id = batch.id)
    ELSE EXISTS (SELECT FROM ingestion.eligible_registry_review item WHERE item.id = observation.id)
  END;
