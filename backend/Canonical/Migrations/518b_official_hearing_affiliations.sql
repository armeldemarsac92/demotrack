-- A reference observes a current function; a hearing provides a dated mention.
-- The historic mapper stored a hearing date directly, the common reader now
-- exposes it through read_model.hearing. Neither the deposit nor the capture is a date of séance.
ALTER TABLE knowledge.government_block_lock RENAME TO projection_block_lock;

ALTER TABLE ingestion.position_observation ADD COLUMN IF NOT EXISTS affiliation_hearing_on date;
CREATE INDEX IF NOT EXISTS official_affiliation_reference_batch ON ingestion.position_observation(batch_id, person_key)
    WHERE affiliation_identity_role = 'reference' AND position_kind <> 'elected_mandate';
CREATE INDEX IF NOT EXISTS official_affiliation_name ON ingestion.person_observation(normalized_name, batch_id, source_entity_id);

CREATE VIEW ingestion.official_hearing_affiliation_input AS
SELECT role.observation_id, role.batch_id, holder.observation_id AS holder_id, employer.observation_id AS employer_id,
       holder.normalized_name AS name, holder.given_name, holder.family_name,
       employer.normalized_name AS institution, role.normalized_title AS title,
       b.source, b.publication_scope, b.revision, role.affiliation_hearing_on,
       role.affiliation_identity_role IS NOT DISTINCT FROM 'reference' AS reference
FROM ingestion.position_observation role
JOIN ingestion.batch b ON b.id = role.batch_id
JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (role.batch_id, role.person_key)
JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id) = (role.batch_id, role.organization_key)
WHERE NOT role.temporal_conflict AND (
    (role.affiliation_identity_role = 'reference' AND role.temporal_status = 'observed_current' AND role.position_kind <> 'elected_mandate')
    OR (b.publication_scope <> '' AND (
            role.affiliation_hearing_on IS NOT NULL
            OR EXISTS (SELECT FROM knowledge.hearing_affiliation_receipt receipt WHERE receipt.mention_id = role.observation_id)
            OR EXISTS (
                SELECT FROM ingestion.observation o JOIN knowledge.document_support support
                    ON (support.source, support.scope, support.external_id) = (b.source, b.publication_scope, o.external_id)
                WHERE o.id = role.observation_id AND support.hearing_review_id IS NOT NULL
            ))
        AND role.affiliation_identity_role IS DISTINCT FROM 'reference'
        AND role.position_kind IN ('professional_affiliation', 'institutional_relations')
        AND role.temporal_status IN ('unknown', 'observed_current')
        AND role.effective_from IS NULL AND role.effective_to IS NULL)
);

CREATE VIEW ingestion.official_hearing_affiliation_dependency AS
SELECT DISTINCT dependency.id AS observation_id, input.batch_id, input.name
FROM ingestion.official_hearing_affiliation_input input
CROSS JOIN LATERAL (VALUES (input.observation_id), (input.holder_id), (input.employer_id)) dependency(id);

CREATE VIEW knowledge.official_hearing_affiliation_proof AS
SELECT input.observation_id, input.holder_id, input.employer_id, input.name, input.institution, input.title,
       input.reference, input.source, jsonb_build_array(input.source, input.publication_scope)::text AS competition_scope,
       person.entity_id, d.id AS document_id, d.producer, d.sha256, d.url, receipt.reference_id AS archived_reference,
       CASE WHEN input.reference OR receipt.mention_id IS NOT NULL THEN position.observed_on
            WHEN dates.conflict OR (dates.hearing_on IS NOT NULL AND input.affiliation_hearing_on IS NOT NULL
                                    AND dates.hearing_on <> input.affiliation_hearing_on) THEN NULL
            ELSE coalesce(dates.hearing_on, input.affiliation_hearing_on) END AS attested_on,
       CASE WHEN support.hearing_review_id IS NOT NULL THEN input.observation_id END AS support_observation_id
FROM ingestion.official_hearing_affiliation_input input
JOIN ingestion.batch b ON b.id = input.batch_id
LEFT JOIN knowledge.hearing_affiliation_receipt receipt ON receipt.mention_id = input.observation_id
JOIN read_model.projected_position projected ON projected.observation_id = input.observation_id
JOIN read_model.projected_identity person ON (person.entity_id, person.observation_id) = (projected.person_id, input.holder_id)
JOIN read_model.projected_identity organization ON (organization.entity_id, organization.observation_id) = (projected.organization_id, input.employer_id)
JOIN ingestion.observation position ON position.id = input.observation_id AND position.assertion_kind = 'official_record'
JOIN ingestion.observation holder ON holder.id = input.holder_id AND holder.assertion_kind = 'official_record'
JOIN ingestion.observation employer ON employer.id = input.employer_id AND employer.assertion_kind = 'official_record'
LEFT JOIN ingestion.observation_document linked ON linked.observation_id = input.observation_id
LEFT JOIN ingestion.observation_document holder_doc ON holder_doc.observation_id = input.holder_id
LEFT JOIN ingestion.observation_document employer_doc ON employer_doc.observation_id = input.employer_id
LEFT JOIN knowledge.document_support support ON (support.source, support.scope, support.external_id) =
    (input.source, input.publication_scope, position.external_id)
JOIN ingestion.document d ON d.id = coalesce(linked.document_id, b.document_id) AND d.source = input.source
LEFT JOIN LATERAL (
    SELECT min(hearing_on) AS hearing_on, count(DISTINCT hearing_on) > 1 AS conflict
    FROM read_model.hearing WHERE observation_id = input.observation_id
) dates ON NOT input.reference
WHERE strpos(input.name, ' ') > 0
  AND (receipt.mention_id IS NOT NULL OR (input.given_name ~ '[[:alpha:]]{2}' AND input.family_name ~ '[[:alpha:]]{2}'))
  AND input.institution <> '' AND input.title <> '' AND d.producer <> '' AND d.url <> ''
  AND CASE WHEN support.hearing_review_id IS NOT NULL THEN
        -- Participants are shared within a reading scope. Their own document link may
        -- be another surviving support; the approved role supplies their joint proof.
        support.withdrawn_at IS NULL AND support.approved IS NOT NULL
        AND support.document_id = linked.document_id
        AND (support.person_key, support.organization_key) = (holder.external_id, employer.external_id)
      ELSE coalesce(holder_doc.document_id, b.document_id) = d.id
        AND coalesce(employer_doc.document_id, b.document_id) = d.id
      END
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document withdrawn WHERE withdrawn.id = d.id)
  AND CASE WHEN receipt.mention_id IS NOT NULL THEN
        (receipt.holder_id, receipt.employer_id) = (input.holder_id, input.employer_id)
        AND EXISTS (SELECT FROM knowledge.current_hearing_affiliation_receipt eligible WHERE eligible.mention_id = receipt.mention_id)
        AND NOT EXISTS (
            SELECT FROM unnest(ARRAY[input.observation_id, input.holder_id, input.employer_id]) piece(id)
            WHERE NOT EXISTS (SELECT FROM ingestion.public_observation o WHERE o.id = piece.id)
        )
      ELSE EXISTS (
            SELECT FROM knowledge.published_revision edition WHERE edition.visible
              AND (edition.source, edition.scope, edition.revision) = (input.source, input.publication_scope, input.revision)
        )
        AND read_model.observation_is_published(input.observation_id)
        AND read_model.observation_is_published(input.holder_id)
        AND read_model.observation_is_published(input.employer_id)
      END
  AND (input.reference OR receipt.mention_id IS NOT NULL OR position.observed_on IS NULL
       OR coalesce(dates.hearing_on, input.affiliation_hearing_on) <= position.observed_on);

-- Legacy fact keys may group dated and undated annex readings together. A
-- particular hearing date belongs only to its own role's documentary support.
DO $$
DECLARE
    body text := pg_get_viewdef('read_model.secondary_document_position'::regclass, true);
BEGIN
    -- Preserve the existing declaration and overlapping-edition branches.
    IF strpos(body, 'PARTITION BY s.source, s.scope, s.fact_key') > 0 THEN
        body := replace(body, 'PARTITION BY s.source, s.scope, s.fact_key',
            'PARTITION BY s.source, s.scope, s.fact_key, (s.approved->>''HearingOn'')');
    ELSIF strpos(body, 'AND peer.withdrawn_at IS NULL') > 0 THEN
        body := replace(body, 'AND peer.withdrawn_at IS NULL',
            'AND (peer.approved->>''HearingOn'') IS NOT DISTINCT FROM (s.approved->>''HearingOn'') AND peer.withdrawn_at IS NULL');
    ELSE
        RAISE EXCEPTION 'Missing document support grouping';
    END IF;
    EXECUTE 'CREATE OR REPLACE VIEW read_model.secondary_document_position AS ' || body;
END;
$$;

-- Keep an affected name pending while an accepted replacement awaits projection.
-- Both the outgoing and incoming witnesses can affect competition.
CREATE VIEW knowledge.official_hearing_affiliation_pending AS
SELECT DISTINCT input.name
FROM ingestion.official_hearing_affiliation_input input
LEFT JOIN knowledge.published_revision projected ON (projected.source, projected.scope) = (input.source, input.publication_scope)
WHERE (projected.revision IS NULL OR input.revision >= projected.revision)
  AND CASE WHEN input.publication_scope = '' THEN EXISTS (
      SELECT FROM ingestion.batch b WHERE b.source = input.source AND b.publication_scope = ''
          AND b.revision > coalesce(projected.revision, 0) AND b.revision >= input.revision)
  ELSE EXISTS (
      SELECT FROM ingestion.source_scope accepted WHERE (accepted.source, accepted.scope) = (input.source, input.publication_scope)
          AND accepted.revision > coalesce(projected.revision, 0) AND accepted.revision >= input.revision)
  END;

CREATE TABLE knowledge.official_hearing_affiliation_recheck (name text PRIMARY KEY);
INSERT INTO knowledge.official_hearing_affiliation_recheck
SELECT DISTINCT name FROM ingestion.official_hearing_affiliation_input WHERE NOT reference;

CREATE FUNCTION knowledge.official_hearing_affiliation_registry_pending(alias uuid) RETURNS boolean
LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT FROM knowledge.registry_followup pending
        JOIN events.event_journal event USING (event_id)
        JOIN knowledge.identity_evidence evidence ON evidence.entity_id = alias
        JOIN ingestion.person_observation mention ON mention.observation_id = evidence.observation_id
        JOIN read_model.projected_identity roster ON (roster.source, roster.revision, roster.kind) =
            (event.source, event.revision, 'person') AND roster.normalized_name = mention.normalized_name
        WHERE pending.kind = 'careers' AND mention.normalized_name <> ''
    );
$$;

-- Readers verify the same immutable observations, the current permission and
-- the concrete date before releasing a decision. A mention grants no employment period.
CREATE VIEW read_model.official_hearing_affiliation_link_evidence AS
SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, d.claim_observation_id, d.decision_observation_id,
       NULL::text AS reference_id, d.rule_version, d.method, reference.holder_id AS canonical_observation_id,
       mention.holder_id AS alias_observation_id, NULL::text AS provider_entity_id
FROM knowledge.identity_candidate d
CROSS JOIN LATERAL (
    SELECT * FROM knowledge.official_hearing_affiliation_proof WHERE observation_id = d.claim_observation_id OFFSET 0
) reference
CROSS JOIN LATERAL (
    SELECT * FROM knowledge.official_hearing_affiliation_proof WHERE observation_id = d.decision_observation_id OFFSET 0
) mention
WHERE (d.method, d.rule_version, d.state) = ('official_position_affiliation', 1, 'confirmed')
  AND reference.reference AND NOT mention.reference
  AND (mention.archived_reference IS NULL OR mention.archived_reference = reference.observation_id)
  AND (reference.entity_id, mention.entity_id, mention.competition_scope) = (d.claimant_id, d.subject_id, d.competition_scope)
  AND (reference.name, reference.institution, reference.title) = (mention.name, mention.institution, mention.title)
  AND reference.source <> mention.source AND reference.producer <> mention.producer AND reference.sha256 <> mention.sha256 AND reference.url <> mention.url
  AND abs(reference.attested_on - mention.attested_on) <= 31
  AND NOT EXISTS (SELECT FROM knowledge.official_hearing_affiliation_pending pending WHERE pending.name = mention.name)
  AND NOT knowledge.official_hearing_affiliation_registry_pending(d.subject_id);

DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NOT NULL THEN
        -- Keep the established publication adapter and its exclusions and cycle checks.
        -- Historical non-hearing attestations continue through their existing reader.
        EXECUTE format('CREATE OR REPLACE VIEW read_model.official_position_affiliation_link_evidence AS
            SELECT old.* FROM (%s) old
            WHERE NOT EXISTS (SELECT FROM ingestion.official_hearing_affiliation_input input
                WHERE input.observation_id = old.decision_observation_id AND NOT input.reference)
            UNION ALL SELECT * FROM read_model.official_hearing_affiliation_link_evidence',
            rtrim(pg_get_viewdef('read_model.official_position_affiliation_link_evidence'::regclass), E'; \n'));
    ELSE
        EXECUTE format('CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS SELECT * FROM (%s) old
            UNION SELECT alias_id FROM read_model.official_hearing_affiliation_link_evidence',
            rtrim(pg_get_viewdef('read_model.directory_alias_candidate'::regclass), E'; \n'));
    END IF;
END;
$$;

DO $$
BEGIN
    EXECUTE format('CREATE VIEW read_model.official_hearing_affiliation_independent_link AS %s',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
END;
$$;

-- The historical publication registry can contain independently corroborated
-- methods which are not exposed by the compact installation. Check those
-- proofs through the registered resolver, excluding this affiliation rule.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        EXECUTE format('CREATE OR REPLACE VIEW read_model.official_hearing_affiliation_independent_link AS
            SELECT old.* FROM (%s) old
            UNION SELECT p.canonical_id, p.alias_id FROM knowledge.identity_publication_link p
            WHERE p.method NOT IN (''official_position_affiliation'', ''reviewed_assembly_hearing_split'')
              AND EXISTS (SELECT FROM read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id,
                  true, ARRAY[''official_position_affiliation'', ''reviewed_assembly_hearing_split'']))',
            rtrim(pg_get_viewdef('read_model.official_hearing_affiliation_independent_link'::regclass), E'; \n'));
    END IF;
END;
$$;

CREATE FUNCTION read_model.official_affiliation_competes(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
BEGIN
    IF NOT EXISTS (
        SELECT FROM knowledge.public_link_candidate prior
        WHERE prior.alias_id = canonical OR prior.canonical_id = alias
           OR (prior.alias_id = alias AND prior.canonical_id <> canonical)
    ) THEN
        RETURN false;
    END IF;
    RETURN EXISTS (
        SELECT FROM read_model.official_hearing_affiliation_independent_link prior
        WHERE prior.alias_id = canonical OR prior.canonical_id = alias
           OR (prior.alias_id = alias AND prior.canonical_id <> canonical)
    );
END;
$$;

-- Select only dossiers whose decisions can concern the requested person.
-- Reading an unrelated identity must not plan the verification of an annex.
CREATE FUNCTION read_model.official_affiliations_for_pair(representative uuid, member uuid)
RETURNS SETOF read_model.official_hearing_affiliation_link_evidence
LANGUAGE plpgsql STABLE STRICT ROWS 1 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    RETURN QUERY SELECT proof.* FROM read_model.official_hearing_affiliation_link_evidence proof
    WHERE (proof.canonical_id, proof.alias_id) = (representative, member)
      AND read_model.territorial_link_allowed(proof.canonical_id, proof.alias_id)
      AND NOT read_model.official_affiliation_competes(proof.canonical_id, proof.alias_id);
END;
$$;

CREATE VIEW read_model.official_affiliation_identity AS
SELECT pair.canonical_id, pair.alias_id, proof.claim_observation_id, proof.decision_observation_id,
       proof.reference_id, proof.rule_version, proof.method, proof.canonical_observation_id,
       proof.alias_observation_id, proof.provider_entity_id
FROM (
    SELECT DISTINCT claimant_id AS canonical_id, subject_id AS alias_id
    FROM knowledge.identity_candidate WHERE (method, rule_version, state) = ('official_position_affiliation', 1, 'confirmed')
) pair
CROSS JOIN LATERAL read_model.official_affiliations_for_pair(pair.canonical_id, pair.alias_id) proof;

DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.current_person_link AS SELECT * FROM (%s) old
        UNION SELECT canonical_id, alias_id FROM read_model.official_affiliation_identity',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
    EXECUTE format('CREATE OR REPLACE VIEW read_model.search_alias AS SELECT * FROM (%s) old
        UNION SELECT alias_id, canonical_id FROM read_model.official_affiliation_identity',
        rtrim(pg_get_viewdef('read_model.search_alias'::regclass), E'; \n'));
END;
$$;

CREATE FUNCTION read_model.official_affiliation_pieces(canonical uuid, alias uuid)
RETURNS TABLE(observation_id bigint, ordinal bigint, kind text, document_id bigint, locator text,
              claim_observation_id bigint, decision_observation_id bigint, support_observation_id bigint)
LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT DISTINCT piece.id, piece.ordinal, piece.kind, piece.document_id, piece.locator,
           link.claim_observation_id, link.decision_observation_id, piece.support_observation_id
    FROM read_model.official_affiliation_identity link
    JOIN ingestion.official_hearing_affiliation_input reference ON reference.observation_id = link.claim_observation_id
    JOIN ingestion.official_hearing_affiliation_input mention ON mention.observation_id = link.decision_observation_id
    JOIN ingestion.batch reference_batch ON reference_batch.id = reference.batch_id
    JOIN ingestion.batch hearing_batch ON hearing_batch.id = mention.batch_id
    JOIN ingestion.observation role ON role.id = mention.observation_id
    LEFT JOIN ingestion.observation_document reference_doc ON reference_doc.observation_id = reference.observation_id
    LEFT JOIN ingestion.observation_document hearing_doc ON hearing_doc.observation_id = mention.observation_id
    LEFT JOIN knowledge.document_support support ON (support.source, support.scope, support.external_id) =
        (mention.source, mention.publication_scope, role.external_id)
        AND support.hearing_review_id IS NOT NULL AND support.withdrawn_at IS NULL
    CROSS JOIN LATERAL (VALUES
        (reference.observation_id, 1::bigint, 'reference_affiliation', coalesce(reference_doc.document_id, reference_batch.document_id), NULL::text, NULL::bigint),
        (reference.employer_id, 2, 'reference_organization', coalesce(reference_doc.document_id, reference_batch.document_id), NULL, NULL),
        (mention.observation_id, 3, 'hearing_affiliation', coalesce(hearing_doc.document_id, hearing_batch.document_id), NULL, NULL),
        (mention.employer_id, 4, 'hearing_organization', coalesce(hearing_doc.document_id, hearing_batch.document_id),
            CASE WHEN support.external_id IS NOT NULL THEN role.locator END,
            CASE WHEN support.external_id IS NOT NULL THEN role.id END)
    ) piece(id, ordinal, kind, document_id, locator, support_observation_id)
    WHERE (link.canonical_id, link.alias_id) = (canonical, alias)
$$;

-- The restored reader already checks the exact public observation, active
-- scope and restrictions. Give the three cited pieces the same lifetime as
-- their specific public link. An adjacent paragraph gains no entitlement.
DO $$
DECLARE
    body text;
    marker constant text := E'    RETURN EXISTS (\n        SELECT FROM knowledge.career_piece AS c';
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN RETURN; END IF;
    body := pg_get_functiondef('read_model.observation_is_published(bigint)'::regprocedure);
    IF strpos(body, marker) = 0 THEN RAISE EXCEPTION 'Missing individual proof guard'; END IF;
    EXECUTE replace(body, marker, $receipt$    IF EXISTS (
        SELECT FROM knowledge.hearing_affiliation_receipt receipt
        JOIN knowledge.identity_candidate decision ON (decision.claim_observation_id, decision.decision_observation_id) =
            (receipt.reference_id, receipt.mention_id)
        WHERE proof_id IN (receipt.mention_id, receipt.holder_id, receipt.employer_id)
          AND (decision.method, decision.rule_version, decision.state) = ('official_position_affiliation', 1, 'confirmed')
          AND EXISTS (
              SELECT FROM read_model.official_affiliations_for_pair(decision.claimant_id, decision.subject_id) proof
              WHERE (proof.claim_observation_id, proof.decision_observation_id) = (receipt.reference_id, receipt.mention_id)
          )
    ) THEN RETURN true; END IF;

$receipt$ || marker);
END;
$$;
