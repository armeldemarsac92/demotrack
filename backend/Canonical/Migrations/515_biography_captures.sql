-- The newest acquisition fences pending readings of an older collection. Members
-- are only the authorized captures. Completion concerns those members; a later
-- collection includes newly authorized notices in its fingerprint.
CREATE TABLE ingestion.biography_capture (
    source text PRIMARY KEY REFERENCES ingestion.source(key),
    captured_at timestamptz NOT NULL,
    fingerprint text NOT NULL,
    members bigint[] NOT NULL,
    gone text[] NOT NULL,
    received integer NOT NULL CHECK (received >= 0),
    ready boolean NOT NULL,
    completed boolean NOT NULL DEFAULT false,
    next_publication date
);

-- Reuse the V publication registry when an accepted stock is restored.
CREATE TABLE IF NOT EXISTS ingestion.bercy_publication_permalink (
    permalink_key text PRIMARY KEY CHECK (permalink_key ~ '^[0-9a-f]{64}$'),
    publication_key text NOT NULL CHECK (publication_key ~ '^[0-9a-f]{64}$')
);

CREATE TABLE ingestion.biography_approval (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.observation(id),
    reading_attempt uuid NOT NULL REFERENCES knowledge.document_analysis_attempt(id),
    review_attempt uuid NOT NULL REFERENCES knowledge.document_analysis_attempt(id),
    approved_passages integer[] NOT NULL CHECK (cardinality(approved_passages) > 0)
);

-- HTML professions remain an internal corroboration of the separately published
-- structured Senate export. The index and profile editions are retained separately.
CREATE TABLE ingestion.biography_senate_check (
    actor_key text PRIMARY KEY,
    actor_observation_id bigint NOT NULL REFERENCES ingestion.observation(id),
    index_sha256 text NOT NULL,
    url text NOT NULL,
    attempted_at timestamptz NOT NULL,
    status text NOT NULL,
    profile_document_id bigint REFERENCES ingestion.document(id),
    profession text,
    CHECK ((status = 'profile-field-observed') = (profile_document_id IS NOT NULL AND profession IS NOT NULL))
);

CREATE TABLE ingestion.biography_senate_index (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    attempted_at timestamptz NOT NULL
);

-- An identifier belongs to one documented episode and its entire set of
-- independent supports. Adapters decide what each documentary source proves.
CREATE TABLE ingestion.biography_organization_attestation (
    role_observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation(observation_id),
    siren text NOT NULL CHECK (siren ~ '^[0-9]{9}$' AND siren <> '000000000'),
    required_documents bigint[] NOT NULL CHECK (cardinality(required_documents) >= 2),
    fingerprint text NOT NULL CHECK (fingerprint ~ '^[0-9a-f]{64}$')
);

CREATE TABLE ingestion.biography_attachment (
    role_observation_id bigint NOT NULL REFERENCES ingestion.biography_organization_attestation(role_observation_id),
    document_id bigint NOT NULL REFERENCES ingestion.document(id),
    support_kind integer NOT NULL CHECK (support_kind BETWEEN 1 AND 3), -- Identifier (1), episode organization (2), or both
    asserted_siren text CHECK (asserted_siren ~ '^[0-9]{9}$' AND asserted_siren <> '000000000'),
    locator text NOT NULL,
    nature text NOT NULL,
    record_url text,
    observed_organization_on date,
    verified_facts jsonb,
    withdrawal_sources text[] NOT NULL CHECK (cardinality(withdrawal_sources) > 0),
    record_wide_withdrawal boolean NOT NULL,
    reading_document_id bigint REFERENCES ingestion.document(id),
    reading_attempt_id uuid REFERENCES knowledge.document_analysis_attempt(id),
    reading_input_sha256 text,
    reading_facts_sha256 text,
    CHECK (((support_kind & 1) <> 0) = (asserted_siren IS NOT NULL)),
    CHECK (num_nonnulls(reading_document_id, reading_attempt_id, reading_input_sha256, reading_facts_sha256) IN (0, 4)),
    PRIMARY KEY (role_observation_id, document_id)
);
CREATE INDEX biography_attachment_document ON ingestion.biography_attachment(document_id);

-- A source can withdraw its own edition, an authoritative record across all
-- its versions, or the document used by the notice. The adapter supplies the
-- applicable withdrawal authorities and the scope of its record's corrections.
CREATE VIEW ingestion.withdrawn_biography_attachment AS
SELECT evidence.role_observation_id, evidence.document_id, w.source, w.scope, w.external_id
FROM ingestion.biography_attachment evidence
JOIN ingestion.document d ON d.id = evidence.document_id
JOIN ingestion.position_observation p ON p.observation_id = evidence.role_observation_id
JOIN ingestion.batch b ON b.id = p.batch_id
JOIN ingestion.withdrawal w ON (
    (w.source = b.source OR w.source = ANY(evidence.withdrawal_sources)) AND w.scope = 'document'
    AND (w.external_id = ANY(d.withdrawal_keys) OR w.external_id = evidence.record_url)
) OR (
    evidence.record_wide_withdrawal AND w.source = ANY(evidence.withdrawal_sources)
    AND (w.external_id = d.source || ':' || d.external_id OR EXISTS (
        SELECT FROM ingestion.document edition
        WHERE (edition.source, edition.external_id) = (d.source, d.external_id)
          AND (w.external_id = ANY(edition.withdrawal_keys) OR w.external_id IN (edition.version, edition.sha256, edition.public_key))
    ))
);

-- Retain the independent answer and the normalized relationship at the same
-- authorized capture. Previously published direct mandates keep their original binding.
CREATE FUNCTION ingestion.bodacc_review_is_current(notice_key text, reading jsonb) RETURNS boolean
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.document_analysis_binding b
        JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
        JOIN ingestion.available_document_reading input ON input.id = b.input_document_id
        JOIN ingestion.document doc ON doc.id = input.id
        WHERE input.id = (reading->>'documentId')::bigint
          AND input.input_sha256 = reading->>'inputSha256'
          AND (doc.source, doc.external_id) = ('bodacc', notice_key)
          AND b.attempt_id = (reading->>'reviewAttemptId')::uuid
          AND b.attempt_id <> (reading->>'attemptId')::uuid
          AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
          AND a.status = 'response_received' AND a.contract_version = 'verified-positions-v1' AND a.prompt_version = '4'
          AND encode(sha256(convert_to(a.anchored_facts::text, 'UTF8')), 'hex') = reading->>'reviewFactsSha256'
    );
$$;

CREATE OR REPLACE FUNCTION ingestion.bodacc_reading_is_current(notice_key text, reading jsonb) RETURNS boolean
LANGUAGE plpgsql STABLE STRICT SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN EXISTS (
        SELECT FROM knowledge.document_normalized_facts AS facts
        JOIN ingestion.document AS input ON input.id = facts.document_id
        WHERE facts.document_id = (reading->>'documentId')::bigint
          AND facts.attempt_id = (reading->>'attemptId')::uuid
          AND facts.input_sha256 = reading->>'inputSha256'
          AND encode(sha256(convert_to(facts.facts::text, 'UTF8')), 'hex') = reading->>'factsSha256'
          AND (input.source, input.external_id) = ('bodacc', notice_key)
    ) AND CASE WHEN reading ? 'reviewAttemptId' OR reading ? 'reviewFactsSha256' THEN
        ingestion.bodacc_review_is_current(notice_key, reading) ELSE true END;
END;
$$;

CREATE VIEW ingestion.current_biography_attachment AS
SELECT evidence.*, d.source, d.external_id, d.url, d.title, d.producer, d.license, d.sha256, d.version
FROM ingestion.biography_attachment evidence
JOIN ingestion.document d ON d.id = evidence.document_id
JOIN ingestion.public_observation role ON role.id = evidence.role_observation_id
JOIN read_model.projected_position p ON p.observation_id = role.id
JOIN ingestion.position_observation detail ON detail.observation_id = role.id
JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (detail.batch_id, detail.person_key)
JOIN ingestion.organization_observation organization ON (organization.batch_id, organization.source_entity_id) = (detail.batch_id, detail.organization_key)
JOIN ingestion.public_observation holder ON holder.id = person.observation_id
JOIN ingestion.public_observation employer ON employer.id = organization.observation_id
JOIN knowledge.source_projection current ON (current.source, current.revision) = (p.source, p.revision)
WHERE NOT EXISTS (SELECT FROM knowledge.superseded_edition old WHERE (old.source, old.revision) = (p.source, p.revision))
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_biography_attachment hidden
                  WHERE (hidden.role_observation_id, hidden.document_id) = (evidence.role_observation_id, evidence.document_id))
  AND CASE WHEN evidence.reading_document_id IS NULL THEN true ELSE EXISTS (
      SELECT FROM knowledge.document_normalized_facts facts
      JOIN ingestion.document input ON input.id = facts.document_id
      WHERE (facts.document_id, facts.attempt_id, facts.input_sha256) =
          (evidence.reading_document_id, evidence.reading_attempt_id, evidence.reading_input_sha256)
        AND encode(sha256(convert_to(facts.facts::text, 'UTF8')), 'hex') = evidence.reading_facts_sha256
        AND (input.source, input.external_id) = (d.source, d.external_id)
  ) END
  AND CASE WHEN evidence.reading_document_id IS NULL THEN true
      WHEN evidence.verified_facts->'verifiedFacts' ? 'representation' THEN
          coalesce(ingestion.bodacc_review_is_current(d.external_id, evidence.verified_facts->'reading'), false)
      WHEN evidence.verified_facts->'reading' ? 'reviewAttemptId' OR evidence.verified_facts->'reading' ? 'reviewFactsSha256' THEN
          coalesce(ingestion.bodacc_review_is_current(d.external_id, evidence.verified_facts->'reading'), false)
      ELSE true END;

-- Publish the surviving document references separately from candidate identifiers.
CREATE VIEW read_model.biography_attachment AS
SELECT role_observation_id, document_id, locator, nature, record_url, observed_organization_on,
       source, external_id, url, title, producer, license, sha256, version
FROM ingestion.current_biography_attachment;

-- Resolve attachments by the observation of the role, for both the
-- positions list and graph proof. The identity itself is a different proof.
CREATE FUNCTION read_model.position_references(role_id bigint, direct_links text[])
RETURNS text[] LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT CASE WHEN EXISTS (
        SELECT FROM ingestion.biography_attachment WHERE role_observation_id = role_id
    ) THEN direct_links || ARRAY(
        SELECT url FROM read_model.biography_attachment
        WHERE role_observation_id = role_id AND NOT url = ANY(direct_links)
        ORDER BY document_id
    ) ELSE direct_links END
$$;

CREATE VIEW ingestion.verified_biography_organization AS
SELECT p.organization_key, p.batch_id, attestation.siren, p.observation_id
FROM ingestion.biography_organization_attestation attestation
JOIN ingestion.position_observation p ON p.observation_id = attestation.role_observation_id
JOIN ingestion.current_biography_attachment evidence ON evidence.role_observation_id = attestation.role_observation_id
GROUP BY p.organization_key, p.batch_id, attestation.siren, p.observation_id, attestation.required_documents
HAVING array_agg(evidence.document_id ORDER BY evidence.document_id) = attestation.required_documents
   AND count(DISTINCT (evidence.source, evidence.external_id)) = count(*)
   AND count(DISTINCT evidence.sha256) = count(*)
   AND count(DISTINCT evidence.url) = count(*)
   AND bit_or(evidence.support_kind) = 3
   AND bool_and(evidence.asserted_siren IS NULL OR evidence.asserted_siren = attestation.siren);

-- Feed the same verified identifier selector as other institutional and registry sources.
DO $biography$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW knowledge.organization_siren AS
        %s
        UNION ALL
        SELECT entry.entity_id, entry.source, entry.source_entity_id, entry.revision, entry.observation_id,
               entry.document_id, o.batch_id, supported.siren, ARRAY['siren:' || supported.siren], 'identity'::text
        FROM read_model.projected_identity entry
        JOIN ingestion.organization_observation o ON o.observation_id = entry.observation_id
        JOIN ingestion.public_observation proof ON proof.id = o.observation_id
        CROSS JOIN LATERAL (
            SELECT min(v.siren) AS siren FROM ingestion.verified_biography_organization v
            WHERE (v.batch_id, v.organization_key) = (o.batch_id, o.source_entity_id)
            HAVING count(DISTINCT v.siren) = 1
        ) supported
        WHERE entry.kind = 'organization' AND o.organization_kind = 'documented_organization'
          AND entry.source_entity_id = o.source_entity_id AND o.invalid_siret IS NOT TRUE
    $view$, rtrim(pg_get_viewdef('knowledge.organization_siren'::regclass, true), ';'));
END
$biography$;

-- Raw identifiers are needed only to find the registry work touched by a
-- change. Episode attestations keep theirs apart from the observed employer,
-- so ordinary selectors cannot mistake an invalidated candidate for a fact.
CREATE VIEW ingestion.organization_identifier_input AS
SELECT observation_id, batch_id, registry_identifiers FROM ingestion.organization_observation
UNION ALL
SELECT employer.observation_id, employer.batch_id, ARRAY['siren:' || attestation.siren]
FROM ingestion.biography_organization_attestation attestation
JOIN ingestion.position_observation p ON p.observation_id = attestation.role_observation_id
JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (p.batch_id, p.organization_key);

DO $refresh$
DECLARE
    body text := pg_get_functiondef('knowledge.refresh_legal_units(uuid[],uuid,text,text)'::regprocedure);
    previous text := E'FROM ingestion.organization_observation AS org\n        JOIN ingestion.observation AS proof ON proof.id = org.observation_id';
    replacement text := replace(previous, 'ingestion.organization_observation', 'ingestion.organization_identifier_input');
BEGIN
    IF strpos(body, previous) = 0 THEN
        RAISE EXCEPTION 'Missing organization input of the registry refresh';
    END IF;
    EXECUTE replace(body, previous, replacement);
END
$refresh$;

-- Withdrawals of supports or of the episode itself must refresh the existing
-- legal unit selection and requests, using the key of the supported observation.
CREATE FUNCTION knowledge.recheck_biography_attachment() RETURNS trigger LANGUAGE plpgsql SET jit = off AS $$
DECLARE
    affected record;
BEGIN
    FOR affected IN
        SELECT DISTINCT p.batch_id, p.organization_key
        FROM ingestion.biography_organization_attestation attestation
        JOIN ingestion.position_observation p ON p.observation_id = attestation.role_observation_id
        JOIN read_model.projected_position published ON published.observation_id = p.observation_id
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (p.batch_id, p.person_key)
        JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (p.batch_id, p.organization_key)
        WHERE EXISTS (SELECT FROM ingestion.withdrawn_biography_attachment hidden
                      JOIN changes withdrawn ON (hidden.source, hidden.scope, hidden.external_id) =
                          (withdrawn.source, withdrawn.scope, withdrawn.external_id)
                      WHERE hidden.role_observation_id = p.observation_id)
           OR (b.source IN (SELECT source FROM changes) AND EXISTS (
               SELECT FROM unnest(ARRAY[p.observation_id, holder.observation_id, employer.observation_id]) endpoint(id)
               WHERE NOT EXISTS (SELECT FROM ingestion.public_observation live WHERE live.id = endpoint.id)))
    LOOP
        PERFORM knowledge.refresh_legal_units(ARRAY[affected.batch_id], NULL, 'observation', affected.organization_key);
    END LOOP;
    RETURN NULL;
END
$$;
CREATE TRIGGER recheck_biography_attachment AFTER INSERT ON ingestion.withdrawal
REFERENCING NEW TABLE AS changes FOR EACH STATEMENT EXECUTE FUNCTION knowledge.recheck_biography_attachment();

-- A restricted HTML profession must disappear when its own profile is revoked.
CREATE FUNCTION ingestion.withdraw_senate_biography_profile() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE ingestion.biography_senate_check AS profile
    SET profession = NULL, profile_document_id = NULL, status = 'withdrawn'
    WHERE profile.profile_document_id IN (SELECT id FROM ingestion.withdrawn_document WHERE source = NEW.source);
    RETURN NULL;
END
$$;
CREATE TRIGGER withdraw_senate_biography_profile AFTER INSERT ON ingestion.withdrawal
FOR EACH ROW WHEN (NEW.source = 'biographies' AND NEW.scope = 'document')
EXECUTE FUNCTION ingestion.withdraw_senate_biography_profile();
