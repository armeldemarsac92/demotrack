ALTER TABLE ingestion.batch ADD COLUMN provider_revision bigint CHECK (provider_revision > 0);

ALTER TABLE ingestion.observation DROP CONSTRAINT observation_kind_check,
    ADD CONSTRAINT observation_kind_check
        CHECK (kind IN ('person', 'organization', 'position', 'relationship', 'nominal_decision', 'declaration',
                        'ballot', 'public_contract', 'amendment', 'lobbying_exercise', 'lobbying_activity',
                        'lobbying_client', 'ethics_opinion', 'recusal', 'wikidata_claim', 'administrative_document',
                        'administrative_assertion', 'registry_unit', 'registry_mandate')),
    ADD CONSTRAINT documentary_review_restricted CHECK (visibility = 'restricted'
        OR kind NOT IN ('wikidata_claim', 'administrative_document', 'administrative_assertion',
                         'registry_unit', 'registry_mandate'));

CREATE TABLE ingestion.wikidata_claim_observation (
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

CREATE TABLE ingestion.administrative_document_observation (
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

CREATE TABLE ingestion.administrative_assertion_observation (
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

CREATE TABLE ingestion.registry_unit_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('registry_unit') STORED,
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    denomination text NOT NULL CHECK (denomination <> ''),
    legal_form text,
    acronym text,
    creation_date date,
    dissolution_date date,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
);

CREATE TABLE ingestion.registry_mandate_observation (
    observation_id bigint PRIMARY KEY,
    kind text GENERATED ALWAYS AS ('registry_mandate') STORED,
    registered_siren text NOT NULL CHECK (registered_siren ~ '^[0-9]{9}$' AND registered_siren <> '000000000'),
    holder_siren text NOT NULL CHECK (holder_siren ~ '^[0-9]{9}$' AND holder_siren <> '000000000'),
    role_code text NOT NULL CHECK (role_code <> ''),
    effective_date date,
    FOREIGN KEY (observation_id, kind) REFERENCES ingestion.observation (id, kind) ON DELETE CASCADE
);

CREATE FUNCTION ingestion.wikidata_biography_is_public(person_key text, official_url text)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM read_model.identity AS person
        JOIN ingestion.source AS active ON (active.key, active.revision) = (person.source, person.revision)
        JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (active.key, active.revision)
        JOIN ingestion.observation_document AS linked ON linked.observation_id = person.observation_id
        JOIN ingestion.document AS notice ON (notice.source, notice.id) = (person.source, linked.document_id)
        JOIN LATERAL (
            SELECT 1
            FROM read_model.projected_position AS candidate
            JOIN ingestion.observation_document AS role_document
                ON (role_document.observation_id, role_document.document_id) = (candidate.observation_id, linked.document_id)
            JOIN LATERAL (
                SELECT 1 FROM ingestion.public_observation
                WHERE id = candidate.observation_id AND assertion_kind = 'official_record' LIMIT 1
            ) AS proof ON true
            WHERE (candidate.source, candidate.revision, candidate.person_id) = (person.source, person.revision, person.entity_id)
              AND read_model.position_proof_is_public(candidate.observation_id)
            LIMIT 1
        ) AS role ON true
        WHERE person.source = 'biographies' AND person.kind = 'person' AND person.source_entity_id = $1 AND notice.url = $2
          AND NOT EXISTS (
              SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = notice.source
                AND withdrawal.scope = 'document' AND withdrawal.external_id IN (notice.external_id, notice.url)
          )
    );
$$;

CREATE FUNCTION ingestion.rne_scope_is_eligible(siren text) RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT ingestion.legal_unit_has_public_attestation($1) AND NOT EXISTS (
        SELECT FROM read_model.legal_unit_status AS legal
        WHERE legal.siren = $1 AND legal.outcome IN ('restricted', 'outside-scope')
    );
$$;

CREATE VIEW ingestion.current_documentary_review AS
SELECT observation.id, batch.source, batch.publication_scope, batch.revision, observation.kind,
       observation.external_id, observation.source_record_id, observation.locator,
       observation.assertion_kind, observation.observed_on, batch.provider_revision,
       document.external_id AS document_key, document.title AS document, document.producer,
       document.url, document.license, document.version, document.sha256, document.collected_at, document.published_on
FROM ingestion.source_scope AS accepted
JOIN knowledge.scope_projection AS projected USING (source, scope, revision)
JOIN ingestion.batch AS batch
    ON (batch.source, batch.publication_scope, batch.revision) = (accepted.source, accepted.scope, accepted.revision)
JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.visibility = 'restricted'
JOIN ingestion.document AS document ON document.id = batch.document_id
WHERE batch.source IN ('wikidata', 'cada', 'inpi')
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS withdrawn WHERE withdrawn.source = batch.source
        AND ((withdrawn.scope = 'document' AND withdrawn.external_id IN (document.external_id, document.url, accepted.scope))
          OR (withdrawn.scope = 'observation' AND withdrawn.external_id IN (observation.external_id, observation.source_record_id)))
  ) AND NOT EXISTS (
      SELECT FROM ingestion.observation_withdrawal_key AS alias
      JOIN ingestion.withdrawal AS withdrawn ON (withdrawn.source, withdrawn.scope, withdrawn.external_id) =
          (batch.source, alias.scope, alias.external_id)
      WHERE alias.observation_id = observation.id
  ) AND CASE batch.source
      WHEN 'wikidata' THEN EXISTS (
          SELECT FROM ingestion.wikidata_claim_observation AS claim
          WHERE claim.observation_id = observation.id AND
            ingestion.wikidata_biography_is_public('biographies:person:' || claim.biography_id, claim.biography_url)
      )
      WHEN 'inpi' THEN ingestion.rne_scope_is_eligible(batch.publication_scope)
          AND (observation.kind <> 'registry_mandate' OR EXISTS (
              SELECT FROM ingestion.registry_mandate_observation AS mandate
              JOIN read_model.legal_unit AS holder ON holder.siren = mandate.holder_siren
              WHERE mandate.observation_id = observation.id
          ))
      ELSE true END;
