ALTER TABLE ingestion.person_observation ADD COLUMN profile_url text;

-- Keep the archived index, individual editions and decisions when upgrading V2.
INSERT INTO ingestion.source (key) VALUES ('hatvp-parliament-proofs') ON CONFLICT DO NOTHING;
DO $schema$
BEGIN
    IF to_regclass('ingestion.hatvp_parliament_index') IS NOT NULL THEN
        RETURN;
    END IF;
    ALTER TABLE ingestion.document ADD COLUMN introduction_origin text
        CHECK (introduction_origin IN ('manual_import', 'scheduled_collection'));
    CREATE TABLE ingestion.hatvp_parliament_index (
        source text PRIMARY KEY CHECK (source = 'hatvp-parliament-proofs'),
        document_id bigint NOT NULL, observed_at timestamptz NOT NULL,
        FOREIGN KEY (source, document_id) REFERENCES ingestion.document (source, id)
    );
    CREATE TABLE ingestion.hatvp_parliament_reference (
        id text PRIMARY KEY CHECK (id ~ '^hatvp:parliament-reference:[0-9a-f]{64}$'),
        actor_key text NOT NULL CHECK (actor_key ~ '^(assemblee:person:PA[0-9]{1,6}|senat:person:[0-9]{5}[A-Z])$'),
        dossier_url text NOT NULL CHECK (starts_with(dossier_url, 'https://www.hatvp.fr/pages_nominatives/')),
        xml_filename text NOT NULL CHECK (right(xml_filename, 4) = '.xml'),
        last_index_id bigint NOT NULL REFERENCES ingestion.document (id), active_since timestamptz NOT NULL,
        check_revision bigint NOT NULL DEFAULT 0, checked_at timestamptz, next_check_at timestamptz,
        outcome text CHECK (outcome IN ('checked', 'missing', 'invalid', 'transient', 'withdrawn')),
        xml_document_id bigint, proved_at timestamptz, valid_until timestamptz,
        checked_export_batch_id uuid REFERENCES ingestion.batch (id), checked_export_matched boolean NOT NULL DEFAULT false,
        CHECK ((xml_document_id IS NULL) = (proved_at IS NULL) AND (proved_at IS NULL) = (valid_until IS NULL))
    );
    CREATE TABLE ingestion.hatvp_parliament_index_entry (
        index_id bigint NOT NULL REFERENCES ingestion.document (id),
        reference_id text NOT NULL REFERENCES ingestion.hatvp_parliament_reference (id),
        locator text NOT NULL CHECK (locator ~ '^csv:row:[0-9]+$'), PRIMARY KEY (index_id, reference_id)
    );
    CREATE TABLE ingestion.hatvp_parliament_xml_proof (
        reference_id text NOT NULL REFERENCES ingestion.hatvp_parliament_reference (id),
        document_id bigint NOT NULL REFERENCES ingestion.document (id),
        declaration_id text NOT NULL CHECK (declaration_id ~ '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$'),
        declaration_version text NOT NULL CHECK (declaration_version ~ '^[A-Za-z0-9._-]{1,32}$'),
        PRIMARY KEY (reference_id, document_id)
    );
    ALTER TABLE ingestion.hatvp_parliament_reference ADD FOREIGN KEY (id, xml_document_id)
        REFERENCES ingestion.hatvp_parliament_xml_proof (reference_id, document_id);
    CREATE INDEX parliament_xml_edition ON ingestion.hatvp_parliament_xml_proof (declaration_id, declaration_version);
    CREATE INDEX parliament_index_dossier ON ingestion.hatvp_parliament_reference (last_index_id, dossier_url);

    CREATE TABLE knowledge.identity_resolution_transition (
        id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
        claim_observation_id bigint NOT NULL, decision_observation_id bigint NOT NULL,
        rule_version integer NOT NULL, method text NOT NULL, previous_state text, current_state text NOT NULL,
        proof_fingerprint bytea CHECK (octet_length(proof_fingerprint) = 32),
        occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(), origin text, proof_collection_origin text,
        FOREIGN KEY (claim_observation_id, decision_observation_id, rule_version, method)
            REFERENCES knowledge.identity_candidate (claim_observation_id, decision_observation_id, rule_version, method)
    );
    CREATE INDEX latest_identity_transition ON knowledge.identity_resolution_transition
        (method, rule_version, claim_observation_id, decision_observation_id, id DESC);
    CREATE TABLE knowledge.hatvp_parliament_decision_evidence (
        canonical_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
        alias_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
        declaration_observation_id bigint NOT NULL REFERENCES ingestion.declaration_observation (observation_id),
        reference_id text NOT NULL, xml_document_id bigint NOT NULL,
        index_document_id bigint NOT NULL, transition_id bigint NOT NULL REFERENCES knowledge.identity_resolution_transition (id),
        PRIMARY KEY (transition_id, reference_id),
        FOREIGN KEY (index_document_id, reference_id) REFERENCES ingestion.hatvp_parliament_index_entry (index_id, reference_id),
        FOREIGN KEY (reference_id, xml_document_id) REFERENCES ingestion.hatvp_parliament_xml_proof (reference_id, document_id)
    );
END
$schema$;

CREATE OR REPLACE VIEW ingestion.current_hatvp_parliament_export AS
SELECT batch.id AS batch_id, export.id AS document_id, export.sha256, export.url
FROM ingestion.batch AS batch
JOIN knowledge.source_projection AS projection USING (source, revision)
JOIN ingestion.document AS export ON export.id = batch.document_id
WHERE batch.source = 'hatvp' AND batch.publication_scope = ''
  AND export.url = 'https://www.hatvp.fr/livraison/merge/declarations.xml'
  AND NOT EXISTS (SELECT FROM ingestion.batch newer WHERE newer.source = batch.source
                  AND newer.publication_scope = '' AND newer.revision > batch.revision)
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = export.id);

CREATE VIEW ingestion.permitted_hatvp_reference AS
SELECT r.id, r.actor_key, r.dossier_url, r.xml_filename, r.last_index_id, r.active_since,
       r.check_revision, r.checked_at, r.next_check_at, r.outcome, r.xml_document_id, r.proved_at, r.valid_until,
       e.locator AS index_locator, catalogue.observed_at AS index_observed_at,
       d.external_id AS index_document_key, d.sha256 AS index_sha256, d.url AS index_url,
       r.checked_export_batch_id, r.checked_export_matched
FROM ingestion.hatvp_parliament_index AS catalogue
JOIN ingestion.document AS d ON d.id = catalogue.document_id
JOIN ingestion.hatvp_parliament_index_entry AS e ON e.index_id = d.id
JOIN ingestion.hatvp_parliament_reference AS r ON (r.id, r.last_index_id) = (e.reference_id, e.index_id)
WHERE d.url = 'https://www.hatvp.fr/livraison/opendata/liste.csv'
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS w WHERE w.source IN (catalogue.source, 'hatvp') AND (
          (w.scope = 'document' AND w.external_id IN (d.external_id, d.sha256, d.url))
          OR (w.scope = 'observation' AND w.external_id IN (r.id, r.actor_key, 'canonical:person:' || r.actor_key))));

CREATE OR REPLACE VIEW ingestion.active_hatvp_parliament_reference AS
SELECT r.* FROM ingestion.permitted_hatvp_reference AS r
WHERE NOT EXISTS (
    SELECT FROM ingestion.permitted_hatvp_reference AS other
    WHERE other.dossier_url = r.dossier_url AND other.actor_key <> r.actor_key);

CREATE VIEW ingestion.permitted_hatvp_xml AS
SELECT r.id, r.actor_key, r.dossier_url, r.xml_filename, r.last_index_id, r.active_since,
       r.check_revision, r.checked_at, r.next_check_at, r.outcome, r.xml_document_id, r.proved_at, r.valid_until,
       r.index_locator, r.index_observed_at, r.index_document_key, r.index_sha256, r.index_url,
       x.declaration_id, x.declaration_version, d.external_id AS xml_document_key, d.sha256 AS xml_sha256, d.url AS xml_url
FROM ingestion.permitted_hatvp_reference AS r
JOIN ingestion.hatvp_parliament_xml_proof AS x ON (x.reference_id, x.document_id) = (r.id, r.xml_document_id)
JOIN ingestion.document AS d ON d.id = x.document_id AND d.source = 'hatvp-parliament-proofs'
WHERE r.proved_at >= r.active_since AND r.valid_until > statement_timestamp()
  AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS w WHERE w.source IN (d.source, 'hatvp') AND w.scope = 'document'
        AND w.external_id IN (d.external_id, d.sha256, d.url,
            'hatvp:parliament-references:' || r.xml_filename || ':' || d.sha256,
            x.declaration_id, 'hatvp:parliament-tuple:' || x.declaration_id || ':' || x.declaration_version));

CREATE OR REPLACE VIEW ingestion.active_hatvp_parliament_xml_proof AS
SELECT xml.* FROM ingestion.permitted_hatvp_xml AS xml
WHERE NOT EXISTS (
    SELECT FROM ingestion.permitted_hatvp_reference AS other
    WHERE other.dossier_url = xml.dossier_url AND other.actor_key <> xml.actor_key);

-- A staff name only affects collection order. A match never proves identity.
CREATE VIEW read_model.parliament_proof_priority AS
SELECT DISTINCT p.normalized_name
FROM read_model.projected_position AS job
JOIN read_model.projected_identity AS p ON p.entity_id = job.person_id
WHERE job.employer_person_id IS NOT NULL;

CREATE OR REPLACE FUNCTION knowledge.hatvp_parliament_filing_name_matches(official_name text, filing_name text)
 RETURNS boolean
 LANGUAGE plpgsql
 IMMUTABLE STRICT
AS $function$
DECLARE
    official text := normalize(lower(regexp_replace(official_name, '^[[:space:]]+|[[:space:]]+$', '', 'g')), NFD);
    filing text := normalize(lower(regexp_replace(filing_name, '^[[:space:]]+|[[:space:]]+$', '', 'g')), NFD);
    filing_position integer := 1;
    letter text;
BEGIN
    IF filing = '' THEN
        RETURN false;
    END IF;

    FOR character_index IN 1..length(official) LOOP
        letter := substring(official, character_index, 1);
        IF letter = substring(filing, filing_position, 1) THEN
            filing_position := filing_position + 1;
        ELSIF ascii(letter) NOT BETWEEN 768 AND 879 THEN
            -- U+0300–U+036F are the Unicode Combining Diacritical Marks used by decomposed Latin accents.
            RETURN false;
        END IF;
    END LOOP;

    RETURN filing_position = length(filing) + 1;
END;
$function$;

-- A conflict is meaningful even if the other chamber is not yet projected.
CREATE VIEW read_model.disputed_filing AS
SELECT DISTINCT mapped.person_id AS entity_id
FROM ingestion.permitted_hatvp_xml AS xml
CROSS JOIN ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.declaration_observation AS filing ON (filing.batch_id, filing.provider_id, filing.provider_version) =
    (export.batch_id, xml.declaration_id, xml.declaration_version)
JOIN knowledge.declaration AS mapped ON mapped.observation_id = filing.observation_id
WHERE EXISTS (SELECT FROM ingestion.public_observation WHERE id = filing.observation_id OFFSET 0)
  AND (EXISTS (SELECT FROM ingestion.permitted_hatvp_reference AS other
               WHERE other.dossier_url = xml.dossier_url AND other.actor_key <> xml.actor_key)
    OR EXISTS (SELECT FROM ingestion.permitted_hatvp_xml AS other
               WHERE (other.declaration_id, other.declaration_version) = (xml.declaration_id, xml.declaration_version)
                 AND (other.actor_key, other.dossier_url) <> (xml.actor_key, xml.dossier_url)));

-- Only a public record from the official roster can corroborate an index reference.
CREATE OR REPLACE VIEW read_model.hatvp_parliament_actor_proof AS
SELECT actor.entity_id, registered.source_entity_id AS actor_key, actor.source, actor.display_name, actor.normalized_name,
       actor.observation_id, proof.locator, d.id AS document_id, d.sha256, d.url, roster.profile_url
FROM (VALUES
      ('assemblee', 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip'),
      ('assemblee-archives', 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip'),
      ('senat', 'https://data.senat.fr/data/senateurs/export_sens.zip')
) AS official(source, url)
JOIN knowledge.source_projection AS current USING (source)
JOIN ingestion.batch AS b USING (source, revision)
JOIN ingestion.document AS d ON d.id = b.document_id AND d.url = official.url
JOIN knowledge.identity AS registered ON registered.source = b.source AND registered.kind = 'person'
CROSS JOIN LATERAL (
    SELECT * FROM read_model.projected_identity AS p
    WHERE p.entity_id = registered.id AND p.source_entity_id = registered.source_entity_id
      AND (p.source, p.revision, p.document_id, p.kind) = (b.source, b.revision, d.id, 'person') LIMIT 1
) AS actor
JOIN ingestion.person_observation AS roster ON roster.observation_id = actor.observation_id
CROSS JOIN LATERAL (
    SELECT source_record_id, locator FROM ingestion.public_observation
    WHERE id = actor.observation_id AND batch_id = b.id AND assertion_kind = 'official_record' LIMIT 1
) AS proof
WHERE b.publication_scope = '' AND NOT EXISTS (
    SELECT FROM ingestion.batch newer
    WHERE newer.source = b.source AND newer.publication_scope = '' AND newer.revision > b.revision)
  AND CASE WHEN b.source = 'senat' THEN
      actor.source_entity_id ~ '^senat:person:[0-9]{5}[A-Z]$' AND proof.source_record_id = actor.source_entity_id
      AND proof.locator ~ '^export_sens\.sql#L[0-9]+ \(sen:[0-9]{5}[A-Z]\)$'
      AND right(proof.locator, 12) = '(sen:' || right(actor.source_entity_id, 6) || ')'
  ELSE proof.source_record_id ~ '^PA[0-9]{1,6}$' AND actor.source_entity_id = 'assemblee:person:' || proof.source_record_id
      AND proof.locator = 'json/acteur/' || proof.source_record_id || '.json#$.acteur.etatCivil.ident'
  END AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS w WHERE w.source = ANY(CASE WHEN b.source = 'senat'
          THEN ARRAY['senat','senat-votes'] ELSE ARRAY['assemblee','assemblee-archives','assemblee-votes'] END)
        AND w.scope = 'observation' AND w.external_id IN (actor.source_entity_id,
            split_part(actor.source_entity_id, ':', 3), 'canonical:person:' || actor.source_entity_id));

-- Decide on the whole filing edition, including other claimants outside the selected chamber.
CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_candidate AS
SELECT actor.entity_id AS canonical_id, author.entity_id AS alias_id, actor.actor_key,
       actor.observation_id AS canonical_observation_id, actor.locator AS canonical_locator,
       actor.document_id AS canonical_document_id, actor.sha256 AS canonical_sha256, actor.url AS canonical_url,
       author.observation_id AS alias_observation_id, person.locator AS alias_locator,
       filing.id AS declaration_observation_id, filing.locator AS declaration_locator,
       xml.declaration_id, xml.declaration_version,
       export.document_id AS export_document_id, export.sha256 AS export_sha256, export.url AS export_url,
       xml.id AS reference_id, xml.dossier_url, xml.last_index_id AS index_document_id,
       xml.index_document_key, xml.index_locator, xml.index_sha256, xml.index_url, xml.index_observed_at,
       xml.xml_document_id, xml.xml_document_key, xml.xml_sha256, xml.xml_url,
       '/declaration/uuid'::text AS xml_uuid_locator, '/declaration/declarationVersion'::text AS xml_version_locator,
       xml.proved_at, xml.valid_until
FROM ingestion.active_hatvp_parliament_xml_proof AS xml
CROSS JOIN ingestion.current_hatvp_parliament_export AS export
JOIN ingestion.declaration_observation AS entry ON (entry.batch_id, entry.provider_id, entry.provider_version) =
    (export.batch_id, xml.declaration_id, xml.declaration_version) AND entry.declaration_kind IN ('DI','DIA')
JOIN knowledge.declaration AS mapped ON mapped.observation_id = entry.observation_id
JOIN read_model.projected_identity AS author ON author.entity_id = mapped.person_id
    AND author.source_entity_id = entry.person_key AND author.source = 'hatvp' AND author.kind = 'person'
    AND author.document_id = export.document_id AND starts_with(author.source_entity_id, 'hatvp:person:')
CROSS JOIN LATERAL (
    SELECT id, locator, external_id FROM ingestion.public_observation
    WHERE id = entry.observation_id AND assertion_kind = 'declaration'
      AND starts_with(external_id, 'hatvp:declaration:') LIMIT 1
) AS filing
CROSS JOIN LATERAL (
    SELECT locator FROM ingestion.public_observation
    WHERE id = author.observation_id AND batch_id = export.batch_id AND assertion_kind = 'declaration'
      AND source_record_id = filing.external_id AND locator = filing.locator || '/general/declarant' LIMIT 1
) AS person
CROSS JOIN LATERAL (
    SELECT * FROM read_model.hatvp_parliament_actor_proof WHERE actor_key = xml.actor_key
    ORDER BY source = 'assemblee-archives' LIMIT 1
) AS actor
WHERE knowledge.hatvp_parliament_filing_name_matches(actor.display_name, author.display_name)
  AND (actor.profile_url IS NULL OR actor.profile_url = xml.dossier_url)
  AND NOT EXISTS (
      SELECT FROM ingestion.active_hatvp_parliament_xml_proof AS other
      WHERE (other.declaration_id, other.declaration_version) = (xml.declaration_id, xml.declaration_version)
        AND (other.actor_key, other.dossier_url) <> (xml.actor_key, xml.dossier_url))
  AND (actor.source <> 'assemblee-archives' OR (
      NOT EXISTS (SELECT FROM ingestion.batch AS next
                      WHERE next.source = 'assemblee' AND next.publication_scope = ''
                        AND next.revision > coalesce((SELECT revision FROM knowledge.source_projection WHERE source = 'assemblee'), 0))))
  AND EXISTS (
      SELECT FROM (
          SELECT observation_id, organization_id, document_id FROM read_model.projected_position
          WHERE person_id = actor.entity_id OFFSET 0
      ) AS held
      JOIN ingestion.position_observation AS term USING (observation_id)
      JOIN read_model.projected_identity AS chamber ON chamber.entity_id = held.organization_id
      JOIN ingestion.organization_observation AS body ON body.observation_id = chamber.observation_id
      WHERE held.document_id = actor.document_id
        AND term.position_kind = 'parliamentary_mandate' AND body.organization_kind = 'parliamentary_chamber'
        AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = held.observation_id OFFSET 0)
        AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = chamber.observation_id OFFSET 0)
      OFFSET 0);

CREATE OR REPLACE VIEW knowledge.hatvp_parliament_active_decision_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.state, e.reference_id,
       e.canonical_observation_id, e.alias_observation_id, e.declaration_observation_id,
       e.xml_document_id, e.index_document_id
FROM knowledge.identity_candidate AS d
CROSS JOIN LATERAL (
    SELECT id, current_state FROM knowledge.identity_resolution_transition AS t
    WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
          (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
    ORDER BY id DESC LIMIT 1
) AS latest
JOIN knowledge.hatvp_parliament_decision_evidence AS e
  ON (e.transition_id, e.canonical_observation_id, e.alias_observation_id) =
     (latest.id, d.claim_observation_id, d.decision_observation_id)
WHERE (d.method, d.rule_version) = ('exact_hatvp_parliament_declaration', 1)
  AND d.state IN ('confirmed', 'ambiguous') AND latest.current_state = d.state;

-- Select the recorded reference before rechecking the public pieces. An older
-- approval can never be reused for a different version or another actor.
CREATE OR REPLACE VIEW read_model.hatvp_parliament_identity_link_evidence AS
SELECT claim.*
FROM knowledge.hatvp_parliament_active_decision_evidence AS accepted
CROSS JOIN LATERAL (
    SELECT * FROM read_model.hatvp_parliament_identity_candidate
    WHERE reference_id = accepted.reference_id LIMIT 1
) AS claim
WHERE accepted.state = 'confirmed'
  AND (claim.canonical_id, claim.alias_id, claim.canonical_observation_id, claim.alias_observation_id,
       claim.declaration_observation_id, claim.xml_document_id, claim.index_document_id) =
      (accepted.canonical_id, accepted.alias_id, accepted.canonical_observation_id, accepted.alias_observation_id,
       accepted.declaration_observation_id, accepted.xml_document_id, accepted.index_document_id);

CREATE FUNCTION knowledge.recheck_provider_links(reason text DEFAULT 'rebuild_repair')
RETURNS void LANGUAGE plpgsql SET jit = off AS $recheck$
DECLARE
    rule CONSTANT text := 'exact_hatvp_parliament_declaration';
    collected_by text;
BEGIN
    IF NOT EXISTS (SELECT FROM ingestion.hatvp_parliament_index) THEN
        RETURN;
    END IF;
    PERFORM pg_advisory_xact_lock(501794120947239668);
    IF reason IN ('scheduled_collection', 'manual_import') THEN
        collected_by := reason;
        reason := CASE WHEN reason = 'manual_import' THEN 'manual_proof_publication' ELSE 'deferred_recheck' END;
    END IF;
    IF to_regclass('knowledge.hatvp_parliament_recheck') IS NOT NULL THEN
        -- Drain previously queued V2 work in the same transaction as the decision.
        WITH pending AS (DELETE FROM knowledge.hatvp_parliament_recheck RETURNING collection_origin)
        SELECT coalesce(collected_by, CASE WHEN count(DISTINCT collection_origin) = 1 THEN min(collection_origin) END)
        INTO collected_by FROM pending;
    END IF;

    WITH statements AS MATERIALIZED (
        SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id, reference_id,
               declaration_observation_id, xml_document_id, index_document_id,
               jsonb_build_array(reference_id, declaration_observation_id, xml_document_id, index_document_id) AS piece
        FROM read_model.hatvp_parliament_identity_candidate
    ), proposals AS (
        SELECT canonical_id, alias_id, canonical_observation_id, alias_observation_id, min(reference_id) AS reference_id,
               sha256(convert_to(jsonb_agg(DISTINCT piece ORDER BY piece)::text, 'UTF8')) AS fingerprint,
               CASE WHEN count(*) OVER (PARTITION BY alias_id) = 1 THEN 'confirmed' ELSE 'ambiguous' END AS state
        FROM statements GROUP BY canonical_id, alias_id, canonical_observation_id, alias_observation_id
    ), prior AS (
        SELECT d.*, latest.proof_fingerprint AS fingerprint, latest.current_state
        FROM knowledge.identity_candidate AS d
        LEFT JOIN LATERAL (
            SELECT proof_fingerprint, current_state FROM knowledge.identity_resolution_transition AS t
            WHERE (t.method, t.rule_version, t.claim_observation_id, t.decision_observation_id) =
                  (d.method, d.rule_version, d.claim_observation_id, d.decision_observation_id)
            ORDER BY id DESC LIMIT 1
        ) AS latest ON true
        WHERE (d.method, d.rule_version) = (rule, 1) AND d.state <> 'superseded'
    ), changed AS MATERIALIZED (
        SELECT coalesce(p.canonical_observation_id, d.claim_observation_id) AS claim,
               coalesce(p.alias_observation_id, d.decision_observation_id) AS decision,
               coalesce(p.canonical_id, d.claimant_id) AS claimant, coalesce(p.alias_id, d.subject_id) AS subject,
               coalesce(p.reference_id, d.reference_id) AS reference_id, p.fingerprint, d.state AS before,
               coalesce(p.state, 'superseded') AS after
        FROM proposals AS p FULL JOIN prior AS d
          ON (d.claim_observation_id, d.decision_observation_id) = (p.canonical_observation_id, p.alias_observation_id)
        WHERE (d.state, d.current_state, d.fingerprint, d.reference_id) IS DISTINCT FROM
              (p.state, p.state, p.fingerprint, p.reference_id)
           OR EXISTS (
               SELECT FROM statements AS s
               WHERE (s.canonical_observation_id, s.alias_observation_id) = (p.canonical_observation_id, p.alias_observation_id)
                 AND NOT EXISTS (SELECT FROM knowledge.hatvp_parliament_active_decision_evidence AS recorded
                     WHERE (recorded.canonical_observation_id, recorded.alias_observation_id,
                            recorded.reference_id, recorded.index_document_id, recorded.xml_document_id) =
                           (s.canonical_observation_id, s.alias_observation_id,
                            s.reference_id, s.index_document_id, s.xml_document_id)))
    ), decisions AS (
        INSERT INTO knowledge.identity_candidate (
            method, rule_version, claim_observation_id, decision_observation_id, claimant_id, subject_id, reference_id, state)
        SELECT rule, 1, claim, decision, claimant, subject, reference_id, after FROM changed
        ON CONFLICT (claim_observation_id, decision_observation_id, rule_version, method)
        DO UPDATE SET state = EXCLUDED.state, reference_id = EXCLUDED.reference_id, evaluated_at = clock_timestamp()
        RETURNING claim_observation_id, decision_observation_id
    ), transitions AS (
        INSERT INTO knowledge.identity_resolution_transition (
            method, rule_version, claim_observation_id, decision_observation_id, previous_state, current_state,
            proof_fingerprint, origin, proof_collection_origin)
        SELECT rule, 1, claim, decision, before, after, fingerprint, reason, collected_by
        FROM changed JOIN decisions ON (claim_observation_id, decision_observation_id) = (claim, decision)
        RETURNING id, claim_observation_id, decision_observation_id
    )
    INSERT INTO knowledge.hatvp_parliament_decision_evidence (
        canonical_observation_id, alias_observation_id, declaration_observation_id, reference_id,
        xml_document_id, index_document_id, transition_id)
    SELECT canonical_observation_id, alias_observation_id, declaration_observation_id, reference_id,
           xml_document_id, index_document_id, t.id
    FROM statements AS s JOIN transitions AS t
      ON (t.claim_observation_id, t.decision_observation_id) = (s.canonical_observation_id, s.alias_observation_id);
END
$recheck$;

-- Keep this lookup out of unrelated directory and graph query plans.
CREATE FUNCTION read_model.parliament_proofs_for_pair(person uuid, declarant uuid)
RETURNS SETOF read_model.hatvp_parliament_identity_link_evidence
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $proof$
BEGIN
    RETURN QUERY SELECT * FROM read_model.hatvp_parliament_identity_link_evidence
    WHERE (canonical_id, alias_id) = (person, declarant);
END
$proof$;

-- Match the existing anchor semantics for the directory, search and graph.
CREATE OR REPLACE VIEW read_model.current_person_link AS
SELECT decision.claimant_id AS canonical_id, decision.subject_id AS alias_id
FROM knowledge.identity_candidate AS decision
WHERE (decision.rule_version, decision.state) = (1, 'confirmed')
  AND decision.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration')
  AND CASE WHEN decision.method = 'exact_provider_id' THEN 2 = (
      SELECT count(*) FROM (VALUES (decision.claimant_id, decision.claim_observation_id),
                                   (decision.subject_id, decision.decision_observation_id)) AS endpoint(id, proof)
      CROSS JOIN LATERAL (
          SELECT FROM read_model.identity AS person
          WHERE (person.entity_id, person.observation_id, person.source_entity_id) =
                (endpoint.id, endpoint.proof, decision.reference_id) LIMIT 1
      ) AS visible)
  ELSE EXISTS (
      SELECT FROM read_model.parliament_proofs_for_pair(decision.claimant_id, decision.subject_id))
  END;

DO $schema$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        -- Preserve exclusions, competing identities and cycle checks on the historical database.
        CREATE OR REPLACE VIEW read_model.current_person_link AS
        SELECT p.canonical_id, p.alias_id FROM knowledge.identity_publication_link AS p
        WHERE p.method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration')
          AND read_model.identity_link_allows_publication(p.canonical_id, p.alias_id)
          AND EXISTS (SELECT FROM read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id) AS v
                      WHERE v.method = p.method);
        RETURN;
    END IF;
    CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS
    SELECT subject_id AS alias_id FROM knowledge.identity_candidate
    WHERE method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration') AND rule_version = 1 AND state = 'confirmed';

    CREATE OR REPLACE VIEW read_model.search_alias AS
    SELECT claimant_id AS alias_id, subject_id AS canonical_id FROM knowledge.identity_candidate
    WHERE (method, rule_version, state) = ('exact_legal_unit_siren', 1, 'confirmed')
    UNION ALL
    SELECT subject_id, claimant_id FROM knowledge.identity_candidate
    WHERE method IN ('exact_provider_id', 'exact_hatvp_parliament_declaration') AND rule_version = 1 AND state = 'confirmed';

    CREATE OR REPLACE FUNCTION read_model.directory_visible_anchor(identity_id uuid) RETURNS uuid
    LANGUAGE sql STABLE STRICT AS $anchor$
        SELECT coalesce((SELECT (array_agg(canonical_id))[1] FROM read_model.current_person_link
                         WHERE alias_id = identity_id HAVING count(DISTINCT canonical_id) = 1), identity_id)
    $anchor$;
END
$schema$;
