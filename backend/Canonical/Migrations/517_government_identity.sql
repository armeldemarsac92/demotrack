-- Government appointment proofs retain the three independent contributions.
-- The original public dossier is the admission receipt on a restored database.
-- Its signature is only a comparison date when all articles attest silence.
CREATE VIEW read_model.archived_government_dossier AS
SELECT NULL::uuid AS canonical_id, NULL::uuid AS alias_id, NULL::uuid AS appointed_id,
       NULL::uuid AS declarant_id, NULL::bigint AS assignment_id, NULL::bigint AS appointment_id,
       NULL::bigint AS mandate_id, NULL::bigint AS filing_id, NULL::text AS reference_id,
       NULL::text AS official_reference, NULL::date AS starts_on, NULL::boolean AS uses_signature,
       NULL::text[] AS silent_act_articles, NULL::integer AS rule_version WHERE false;

DO $$
BEGIN
    IF to_regclass('read_model.government_identity_proof_evidence') IS NULL THEN
        RETURN;
    END IF;
    -- Apply the whole-act check to the existing public proof adapter as well
    -- as the current person links. This preserves its published exclusions,
    -- transitions and dossier-wide competition checks.
    EXECUTE format('CREATE OR REPLACE VIEW read_model.government_identity_proof_evidence AS
        SELECT proof.* FROM (%s) proof
        JOIN ingestion.nominal_decision_observation decision ON decision.observation_id = proof.jorf_observation_id
        WHERE CASE WHEN proof.uses_signature THEN decision.signed_on = proof.starts_on
                   AND cardinality(ingestion.silent_act_articles(decision.observation_id)) > 0
              ELSE decision.effective_on = proof.starts_on END',
        rtrim(pg_get_viewdef('read_model.government_identity_proof_evidence'::regclass), E'; \n'));

    -- Multiple links can reuse the same proof lookup in one profile.
    ALTER FUNCTION read_model.government_identity_proof_evidence_for(uuid)
        SET plan_cache_mode = force_generic_plan;

    CREATE OR REPLACE VIEW read_model.archived_government_dossier AS
    SELECT proof.canonical_id, proof.alias_id, proof.jorf_id AS appointed_id, proof.hatvp_id AS declarant_id,
           proof.dila_observation_id AS assignment_id, proof.jorf_observation_id AS appointment_id,
           proof.hatvp_observation_id AS mandate_id, proof.hatvp_declaration_observation_id AS filing_id,
           proof.reference_id, proof.official_reference, proof.starts_on, proof.uses_signature,
           CASE WHEN proof.uses_signature THEN ingestion.silent_act_articles(proof.jorf_observation_id) END AS silent_act_articles,
           1 AS rule_version
    FROM read_model.government_identity_proof proof
    WHERE NOT EXISTS (
        SELECT FROM read_model.nominal_identity_link_evidence nominal
        WHERE (nominal.canonical_id, nominal.alias_id) = (proof.canonical_id, proof.alias_id)
    ) AND read_model.identity_link_allows_publication(proof.canonical_id, proof.alias_id);
END;
$$;

-- Preserve the distinction between the role supplied by the official act
-- and a title obtained from a corroborated reading of that type of act.
ALTER TABLE ingestion.nominal_decision_observation ADD COLUMN government_capacity text
    CHECK (government_capacity IS NULL OR (government_capacity IN ('member', 'head')
        AND coalesce(government_role, extracted_role_title) IS NOT NULL AND decision_kind = 'nomination'));

-- Dependency keys of previously admitted dossiers survive the loss of
-- their last visible proof. Never use these historical keys to grant access.
CREATE VIEW knowledge.archived_government_dependency AS
SELECT NULL::uuid AS canonical_id, NULL::uuid AS appointed_id, NULL::uuid AS declarant_id,
       NULL::bigint AS assignment_id, NULL::bigint AS appointment_id,
       NULL::bigint AS mandate_id, NULL::bigint AS filing_id, NULL::text AS text_id WHERE false;
DO $$
BEGIN
    IF to_regclass('knowledge.government_identity_decision_evidence') IS NULL THEN RETURN; END IF;
    CREATE OR REPLACE VIEW knowledge.archived_government_dependency AS
    SELECT DISTINCT d.claimant_id AS canonical_id, e.jorf_id AS appointed_id, d.subject_id AS declarant_id,
           e.dila_observation_id AS assignment_id, e.jorf_observation_id AS appointment_id,
           e.hatvp_observation_id AS mandate_id, e.hatvp_declaration_observation_id AS filing_id, appointment.text_id
    FROM knowledge.government_identity_decision_evidence e
    JOIN knowledge.identity_resolution_transition t ON t.id = e.transition_id
    JOIN knowledge.identity_candidate d ON (d.claim_observation_id, d.decision_observation_id, d.rule_version, d.method) =
        (t.claim_observation_id, t.decision_observation_id, t.rule_version, t.method)
    JOIN ingestion.nominal_decision_observation appointment ON appointment.observation_id = e.jorf_observation_id;
END;
$$;

-- Candidate selection and adjudication use the common reconciliation blocks in
-- GovernmentIdentityProjection. Store each change with its documentary basis.
CREATE INDEX typed_government_appointment ON ingestion.nominal_decision_observation(observation_id)
    WHERE (government_role IS NOT NULL OR government_capacity IS NOT NULL) AND decision_kind = 'nomination';
CREATE INDEX government_appointment_holder ON ingestion.nominal_decision_observation(batch_id, person_key)
    WHERE (government_role IS NOT NULL OR government_capacity IS NOT NULL) AND decision_kind = 'nomination';

-- Select and lock the spelling component of the changed reference and day
-- blocks. Old observations remain valid dependency keys after retirement.
CREATE INDEX government_holder_name ON ingestion.person_observation(normalized_name);
CREATE INDEX government_position_holder ON ingestion.position_observation(batch_id, person_key);
CREATE INDEX government_position_office ON ingestion.position_observation(batch_id, organization_key);

-- Timing reviews need not themselves admit a public batch. Preserve their
-- exact dependency before the private capture can be redacted.
CREATE TRIGGER mark_government_timing_change BEFORE UPDATE OF withdrawn_at ON knowledge.document_analysis_binding
    FOR EACH ROW WHEN (OLD.withdrawn_at IS DISTINCT FROM NEW.withdrawn_at AND OLD.admitted_batch_id IS NULL
        AND OLD.input_document_id IS NOT NULL)
    EXECUTE FUNCTION knowledge.mark_projection_change();
CREATE INDEX government_timing_review ON ingestion.nominal_article_scope USING gin(timing_reviews)
    WHERE cardinality(timing_reviews) > 0;

-- The authority adapter owns the exact forms of a public reference. Neither
-- the decision policy nor its block selection assumes a particular producer.
CREATE FUNCTION knowledge.government_appointment_reference(authority text, text_id text, article_id text)
RETURNS SETOF text LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT reference FROM unnest(ARRAY[
        'https://www.legifrance.gouv.fr/jorf/id/' || text_id,
        'https://www.legifrance.gouv.fr/jorf/texte_jo/' || text_id,
        'https://www.legifrance.gouv.fr/jorf/id/' || text_id || '#' || article_id,
        'https://www.legifrance.gouv.fr/jorf/article_jo/' || article_id
    ]) reference WHERE authority = 'jorf';
$$;

-- A block may refer to a future appointment even before its raw act arrives.
-- Keep the admissible reference forms alongside the authority adapter.
CREATE FUNCTION knowledge.is_government_appointment_reference(reference text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT starts_with(reference, 'https://www.legifrance.gouv.fr/jorf/id/')
        OR starts_with(reference, 'https://www.legifrance.gouv.fr/jorf/texte_jo/')
        OR starts_with(reference, 'https://www.legifrance.gouv.fr/jorf/article_jo/');
$$;

-- Exact block keys serialize changes to the common candidate count. They
-- carry no proof data and avoid consuming advisory-lock memory per episode.
CREATE TABLE knowledge.government_block_lock (key bigint PRIMARY KEY);

CREATE FUNCTION knowledge.government_withdrawal_reference(reference text)
RETURNS TABLE(text_id text, article_id text) LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT (regexp_match(reference, '^(?:https://www\.legifrance\.gouv\.fr/jorf/(?:id|texte_jo)/)?(JORFTEXT[0-9]{12})(?:#JORFARTI[0-9]{12})?$'))[1],
           (regexp_match(reference, '^(?:https://www\.legifrance\.gouv\.fr/jorf/article_jo/|https://www\.legifrance\.gouv\.fr/jorf/id/JORFTEXT[0-9]{12}#)?(JORFARTI[0-9]{12})$'))[1];
$$;

CREATE TABLE knowledge.government_dossier_resolution (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    holder_name text NOT NULL CHECK (holder_name <> ''),
    canonical_id uuid NOT NULL REFERENCES knowledge.identity(id),
    appointed_id uuid NOT NULL REFERENCES knowledge.identity(id),
    declarant_id uuid NOT NULL REFERENCES knowledge.identity(id),
    assignment_id bigint NOT NULL REFERENCES ingestion.observation(id),
    appointment_id bigint NOT NULL REFERENCES ingestion.observation(id),
    mandate_id bigint NOT NULL REFERENCES ingestion.observation(id),
    filing_id bigint NOT NULL REFERENCES ingestion.observation(id),
    reference_id text NOT NULL,
    official_reference text NOT NULL,
    starts_on date NOT NULL,
    uses_signature boolean NOT NULL,
    silent_act_articles text[],
    support_ids bigint[] NOT NULL,
    state text NOT NULL CHECK (state IN ('confirmed', 'ambiguous')),
    rule_version integer NOT NULL CHECK (rule_version = 2),
    origin text NOT NULL,
    changed_in xid8 NOT NULL DEFAULT pg_current_xact_id(),
    recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    retired_at timestamptz,
    retired_origin text,
    CHECK (canonical_id <> appointed_id AND canonical_id <> declarant_id AND appointed_id <> declarant_id),
    CHECK (NOT uses_signature OR coalesce(cardinality(silent_act_articles), 0) > 0)
);
CREATE UNIQUE INDEX current_government_dossier_proof ON knowledge.government_dossier_resolution
    (assignment_id, appointment_id, mandate_id, filing_id, rule_version) WHERE retired_at IS NULL;
CREATE INDEX current_government_dossier_anchor ON knowledge.government_dossier_resolution(canonical_id) WHERE retired_at IS NULL;
CREATE INDEX current_government_dossier_appointee ON knowledge.government_dossier_resolution(appointed_id) WHERE retired_at IS NULL;
CREATE INDEX current_government_dossier_declarant ON knowledge.government_dossier_resolution(declarant_id) WHERE retired_at IS NULL;

CREATE INDEX current_government_dossier_holder ON knowledge.government_dossier_resolution(holder_name) WHERE retired_at IS NULL;
CREATE INDEX current_government_dossier_support ON knowledge.government_dossier_resolution USING gin(support_ids) WHERE retired_at IS NULL;
CREATE INDEX current_government_dossier_silent_articles ON knowledge.government_dossier_resolution USING gin(silent_act_articles) WHERE retired_at IS NULL;

CREATE TRIGGER mark_government_change BEFORE UPDATE ON knowledge.government_dossier_resolution
    FOR EACH ROW EXECUTE FUNCTION knowledge.mark_projection_change();
CREATE INDEX government_dossier_change ON knowledge.government_dossier_resolution(changed_in);

-- A confirmed or retired link can change the representative of either
-- witness. A competing anchor can also change the visibility of an existing
-- dossier without changing the dossier itself.
CREATE VIEW knowledge.changed_person_link AS
WITH changed AS MATERIALIZED (
    SELECT endpoint.id AS entity_id, d.method
    FROM knowledge.identity_candidate d
    CROSS JOIN LATERAL (VALUES (d.claimant_id), (d.subject_id)) endpoint(id)
    WHERE d.changed_in = pg_current_xact_id_if_assigned() AND d.method <> 'named_document_citation'
), dossiers AS (
    SELECT canonical_id, appointed_id, declarant_id FROM knowledge.government_dossier_resolution
    WHERE changed_in = pg_current_xact_id_if_assigned()
    UNION ALL
    SELECT d.canonical_id, d.appointed_id, d.declarant_id
    FROM changed c JOIN knowledge.government_dossier_resolution d
        ON c.entity_id IN (d.canonical_id, d.appointed_id, d.declarant_id)
    WHERE c.method <> 'mandate_summary' AND d.retired_at IS NULL AND d.state = 'confirmed'
)
SELECT entity_id, method FROM changed
UNION ALL
SELECT endpoint.id, 'government_appointment' FROM dossiers d
CROSS JOIN LATERAL (VALUES (d.canonical_id), (d.appointed_id), (d.declarant_id)) endpoint(id);

-- The graph first selects potential endpoints from stored decisions. The
-- existing public-link check still adjudicates visibility.
DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW knowledge.confirmed_identity_pair AS SELECT * FROM (%s) prior
        UNION ALL SELECT d.canonical_id, member.alias_id, ''government_appointment''::text
        FROM knowledge.government_dossier_resolution d
        CROSS JOIN LATERAL (VALUES (d.appointed_id), (d.declarant_id)) member(alias_id)
        WHERE d.retired_at IS NULL AND d.state = ''confirmed''',
        rtrim(pg_get_viewdef('knowledge.confirmed_identity_pair'::regclass), E'; \n'));
END;
$$;

CREATE TABLE operations.government_dossier_recovery (pending boolean PRIMARY KEY CHECK (pending));
INSERT INTO operations.government_dossier_recovery VALUES (true);

-- Permissions still apply independently of the stored conclusion. A change to
-- the authorized whole-act reading can revoke use of the signature immediately.
CREATE VIEW ingestion.withdrawn_person_profile AS
SELECT i.id FROM ingestion.withdrawal w
JOIN knowledge.identity i ON (i.source, i.kind, i.source_entity_id) =
    (w.source, 'person', substr(w.external_id, length('canonical:person:') + 1))
WHERE w.scope = 'observation' AND starts_with(w.external_id, 'canonical:person:');

CREATE VIEW read_model.current_government_resolution AS
SELECT d.* FROM knowledge.government_dossier_resolution d
JOIN ingestion.nominal_decision_observation decision ON decision.observation_id = d.appointment_id
WHERE d.retired_at IS NULL
  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_person_profile WHERE id = d.canonical_id)
  AND NOT EXISTS (
    SELECT FROM unnest(d.support_ids) support(id) WHERE NOT read_model.observation_is_published(support.id)
) AND CASE WHEN d.uses_signature THEN decision.signed_on = d.starts_on
    AND ingestion.silent_act_articles(d.appointment_id) = d.silent_act_articles
    ELSE decision.effective_on = d.starts_on END;

-- Preserve the preceding proof families so incompatible public anchors can
-- veto a proposed dossier, even before a fresh admission is persisted.
DO $$
BEGIN
    EXECUTE format('CREATE VIEW read_model.non_government_person_link AS %s',
        rtrim(pg_get_viewdef('read_model.current_person_link'::regclass), E'; \n'));
    EXECUTE format('CREATE VIEW read_model.prior_person_anchor AS %s',
        rtrim(pg_get_viewdef('read_model.independent_person_anchor'::regclass), E'; \n'));
END;
$$;

-- Restored databases publish through the retained adapter, which also owns
-- exclusion and cycle checks. New derived dossiers cannot bypass those checks.
CREATE FUNCTION read_model.government_dossier_allowed(canonical uuid, appointed uuid, declarant uuid)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$ SELECT true $$;
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        CREATE OR REPLACE FUNCTION read_model.government_dossier_allowed(canonical uuid, appointed uuid, declarant uuid)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $allowed$
            SELECT NOT read_model.identity_link_excluded(canonical, appointed)
               AND NOT read_model.identity_link_excluded(canonical, declarant)
               AND NOT read_model.identity_link_excluded(appointed, declarant)
               AND NOT read_model.identity_link_closes_cycle(canonical, appointed, true,
                   ARRAY['government_appointment','mandate_summary','named_document_citation'])
               AND NOT read_model.identity_link_closes_cycle(canonical, declarant, true,
                   ARRAY['government_appointment','mandate_summary','named_document_citation'])
        $allowed$;

        -- A holder attestation has its own check against the publication
        -- index. Its public adapter can request government dossiers again.
        -- Evaluate its documentary basis first, independently of this family.
        CREATE VIEW read_model.pre_attestation_anchor AS
        SELECT p.canonical_id, p.alias_id FROM knowledge.identity_publication_link p
        WHERE p.method NOT IN ('official_holder_attestation','government_appointment','mandate_summary','named_document_citation')
          AND EXISTS (
              SELECT FROM read_model.visible_identity_links_for_pair(p.canonical_id, p.alias_id, true,
                  ARRAY['official_holder_attestation','government_appointment','mandate_summary','named_document_citation'])
          );

        CREATE OR REPLACE VIEW read_model.independent_holder_anchor AS
        SELECT DISTINCT proof.canonical_id, proof.alias_id
        FROM read_model.official_holder_current_proof_group proof
        WHERE (SELECT count(*) FROM read_model.projected_identity p
               WHERE p.entity_id IN (proof.canonical_id, proof.alias_id)
                 AND read_model.observation_is_published(p.observation_id)) = 2
          AND NOT read_model.identity_link_excluded(proof.canonical_id, proof.alias_id,
              ARRAY['government_appointment','mandate_summary','named_document_citation'])
          AND NOT EXISTS (
              SELECT FROM read_model.pre_attestation_anchor prior
              WHERE prior.alias_id = proof.canonical_id OR
                    (prior.alias_id = proof.alias_id AND prior.canonical_id <> proof.canonical_id)
          );

        CREATE OR REPLACE VIEW read_model.prior_person_anchor AS
        SELECT * FROM read_model.pre_attestation_anchor
        UNION ALL SELECT canonical_id, alias_id FROM read_model.independent_holder_anchor
        UNION ALL SELECT canonical_id, alias_id FROM knowledge.current_career_support;
    END IF;
END;
$$;

-- A possible competing endpoint comes from a confirmed decision or, on a
-- restored database, the retained publication index. Only an independently
-- visible proof can veto a dossier.
CREATE VIEW knowledge.public_link_candidate AS
SELECT canonical_id, alias_id FROM knowledge.confirmed_identity_pair;
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NOT NULL THEN
        CREATE OR REPLACE VIEW knowledge.public_link_candidate AS
        SELECT canonical_id, alias_id FROM knowledge.confirmed_identity_pair
        UNION ALL SELECT canonical_id, alias_id FROM knowledge.identity_publication_link;
    END IF;
END;
$$;

-- Avoid planning all the other proof families when no candidate can conflict.
-- Existing publication anchors and exclusions remain an independent veto.
CREATE FUNCTION read_model.government_dossier_publishable(canonical uuid, appointed uuid, declarant uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
BEGIN
    IF NOT read_model.government_dossier_allowed(canonical, appointed, declarant) OR EXISTS (
        SELECT FROM read_model.archived_government_dossier old
        WHERE old.alias_id IN (appointed, declarant, canonical)
           OR old.canonical_id IN (appointed, declarant)
    ) THEN
        RETURN false;
    END IF;
    IF NOT EXISTS (
        SELECT FROM knowledge.public_link_candidate other
        WHERE other.alias_id = canonical OR other.canonical_id IN (appointed, declarant)
           OR (other.alias_id IN (appointed, declarant) AND other.canonical_id <> canonical)
    ) THEN
        RETURN true;
    END IF;
    RETURN NOT EXISTS (
        SELECT FROM read_model.prior_person_anchor other
        WHERE other.alias_id = canonical OR other.canonical_id IN (appointed, declarant)
           OR (other.alias_id IN (appointed, declarant) AND other.canonical_id <> canonical)
    );
END;
$$;

CREATE VIEW read_model.government_dossier AS
SELECT * FROM read_model.archived_government_dossier
UNION ALL
SELECT d.canonical_id, member.alias_id, d.appointed_id, d.declarant_id,
       d.assignment_id, d.appointment_id, d.mandate_id, d.filing_id,
       d.reference_id, d.official_reference, d.starts_on, d.uses_signature, d.silent_act_articles, d.rule_version
FROM read_model.current_government_resolution d
CROSS JOIN LATERAL (VALUES (d.appointed_id), (d.declarant_id)) member(alias_id)
WHERE d.state = 'confirmed'
  AND read_model.government_dossier_publishable(d.canonical_id, d.appointed_id, d.declarant_id);

-- The independent proof families retain their existing filters. Only
-- publishable dossiers are anchors for summaries and named references.
DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.independent_person_anchor AS
        SELECT * FROM (%s) prior UNION ALL SELECT canonical_id, alias_id FROM read_model.government_dossier',
        rtrim(pg_get_viewdef('read_model.independent_person_anchor'::regclass), E'; \n'));
END;
$$;

-- Identity membership is shared across episodes, while each documentary link
-- retains the four observations that identify its dossier.
CREATE VIEW read_model.government_identity AS
SELECT p.canonical_id, p.alias_id, 'government_appointment'::text AS method, p.rule_version, p.reference_id,
       anchor.observation_id AS canonical_observation_id, member.observation_id AS alias_observation_id,
       p.assignment_id, p.appointment_id, p.mandate_id, p.filing_id,
       p.official_reference, p.starts_on, p.uses_signature, p.silent_act_articles
FROM read_model.government_dossier p
CROSS JOIN LATERAL (
    SELECT observation_id FROM read_model.published_identity WHERE entity_id = p.canonical_id AND kind = 'person'
    ORDER BY revision DESC, observation_id DESC LIMIT 1
) anchor
CROSS JOIN LATERAL (
    SELECT observation_id FROM read_model.published_identity WHERE entity_id = p.alias_id AND kind = 'person'
    ORDER BY revision DESC, observation_id DESC LIMIT 1
) member;

-- On a restored database the common publication index must contain the
-- dossier members before its visibility checks can consider either link.
-- Keep the archived adapter and its documentary neighbor lookup distinct
-- from the freshly adjudicated evidence.
DO $$
BEGIN
    IF to_regclass('knowledge.identity_publication_link') IS NULL THEN RETURN; END IF;

    CREATE VIEW knowledge.government_publication_members AS
    SELECT canonical_id, alias_id FROM knowledge.government_identity_member
    UNION ALL
    SELECT d.canonical_id, member.alias_id
    FROM knowledge.government_dossier_resolution d
    CROSS JOIN LATERAL (VALUES (d.appointed_id), (d.declarant_id)) member(alias_id)
    WHERE d.retired_at IS NULL AND d.state = 'confirmed';

    CREATE VIEW read_model.government_dossier_link_evidence AS
    SELECT d.canonical_id, member.alias_id, d.assignment_id AS claim_observation_id,
           d.appointment_id AS decision_observation_id, d.reference_id, d.rule_version,
           'government_appointment'::text AS method, d.assignment_id AS canonical_observation_id,
           CASE WHEN member.alias_id = d.appointed_id THEN d.appointment_id ELSE d.filing_id END AS alias_observation_id,
           NULL::text AS provider_entity_id
    FROM read_model.current_government_resolution d
    CROSS JOIN LATERAL (VALUES (d.appointed_id), (d.declarant_id)) member(alias_id)
    WHERE d.state = 'confirmed';

    CREATE VIEW read_model.government_publication_evidence AS
    SELECT * FROM read_model.government_identity_link_evidence
    UNION ALL SELECT * FROM read_model.government_dossier_link_evidence;

    CREATE VIEW read_model.government_publication_proof AS
    SELECT * FROM read_model.visible_government_identity_link
    UNION ALL
    SELECT d.canonical_id, d.alias_id, d.assignment_id, d.appointment_id, d.reference_id, d.rule_version,
           'government_appointment'::text, d.assignment_id,
           CASE WHEN d.alias_id = d.appointed_id THEN d.appointment_id ELSE d.filing_id END,
           NULL::text
    FROM read_model.government_dossier d WHERE d.rule_version = 2;

    CREATE FUNCTION read_model.government_publication_proof_at(requested_canonical uuid, requested_alias uuid)
    RETURNS SETOF read_model.visible_identity_link LANGUAGE plpgsql STABLE STRICT
    SET jit = off SET plan_cache_mode = force_generic_plan AS $proof$
    BEGIN
        RETURN QUERY SELECT proof.* FROM read_model.government_publication_proof proof
        WHERE (proof.canonical_id, proof.alias_id) = (requested_canonical, requested_alias);
    END;
    $proof$;

    UPDATE knowledge.identity_publication_proof_adapter
    SET members_view = 'knowledge.government_publication_members'::regclass,
        neighbor_view = 'read_model.government_publication_evidence'::regclass,
        proof_view = 'read_model.government_publication_proof'::regclass,
        pair_lookup = 'read_model.government_publication_proof_at'::regproc
    WHERE method = 'government_appointment';

    CREATE FUNCTION knowledge.refresh_government_publication_after_write()
    RETURNS trigger LANGUAGE plpgsql AS $refresh$
    DECLARE
        aliases uuid[];
    BEGIN
        aliases := ARRAY(
            SELECT appointed_id FROM written_dossiers WHERE state = 'confirmed'
            UNION SELECT declarant_id FROM written_dossiers WHERE state = 'confirmed'
        );
        IF TG_OP = 'UPDATE' THEN
            aliases := aliases || ARRAY(
                SELECT appointed_id FROM previous_dossiers WHERE state = 'confirmed'
                UNION SELECT declarant_id FROM previous_dossiers WHERE state = 'confirmed'
            );
        END IF;
        PERFORM knowledge.refresh_identity_publication(aliases);
        RETURN NULL;
    END;
    $refresh$;
    CREATE TRIGGER refresh_government_publication_insert AFTER INSERT ON knowledge.government_dossier_resolution
        REFERENCING NEW TABLE AS written_dossiers FOR EACH STATEMENT
        EXECUTE FUNCTION knowledge.refresh_government_publication_after_write();
    CREATE TRIGGER refresh_government_publication_update AFTER UPDATE ON knowledge.government_dossier_resolution
        REFERENCING OLD TABLE AS previous_dossiers NEW TABLE AS written_dossiers FOR EACH STATEMENT
        EXECUTE FUNCTION knowledge.refresh_government_publication_after_write();
END;
$$;

-- Keep the preceding families, including the territorial proof of 514.
CREATE OR REPLACE VIEW read_model.current_person_link AS
SELECT * FROM read_model.non_government_person_link
UNION SELECT canonical_id, alias_id FROM read_model.government_identity;

DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.directory_alias_candidate AS SELECT * FROM (%s) existing
            UNION SELECT alias_id FROM read_model.government_identity',
            rtrim(pg_get_viewdef('read_model.directory_alias_candidate'::regclass), E'; \n'));
    EXECUTE format('CREATE OR REPLACE VIEW read_model.search_alias AS SELECT * FROM (%s) existing
            UNION SELECT alias_id, canonical_id FROM read_model.government_identity',
            rtrim(pg_get_viewdef('read_model.search_alias'::regclass), E'; \n'));
END;
$$;

-- The profile already selected a published dossier. Read precisely its four
-- pieces without resolving all the other dossiers of the same identity pair.
CREATE FUNCTION read_model.government_dossier_pieces(assignment bigint, appointment bigint, mandate bigint, filing bigint,
                                                     official_reference text)
RETURNS TABLE(ordinal integer, kind text, observation_id bigint, locator text, context_locator text, record_url text,
              title text, excerpt text, context_excerpt text)
LANGUAGE sql STABLE STRICT ROWS 4 SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT piece.ordinal, piece.kind, proof.id, proof.locator, decision.context_locator,
           CASE WHEN piece.kind = 'appointment' THEN official_reference END,
           decision.title, decision.excerpt, decision.context_excerpt
    FROM (VALUES
        (1, 'assignment', assignment),
        (2, 'appointment', appointment),
        (3, 'declared_mandate', mandate),
        (4, 'declaration', filing)
    ) piece(ordinal, kind, id)
    JOIN ingestion.public_observation proof ON proof.id = piece.id
    LEFT JOIN ingestion.nominal_decision_observation decision ON decision.observation_id = proof.id;
$$;

CREATE FUNCTION read_model.government_pieces(canonical uuid, alias uuid)
RETURNS TABLE(ordinal integer, kind text, observation_id bigint, locator text, context_locator text, record_url text,
              title text, excerpt text, context_excerpt text,
              assignment_id bigint, appointment_id bigint, mandate_id bigint, filing_id bigint)
LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
    SELECT DISTINCT piece.*, p.assignment_id, p.appointment_id, p.mandate_id, p.filing_id
    FROM read_model.government_dossier p
    CROSS JOIN LATERAL read_model.government_dossier_pieces(p.assignment_id, p.appointment_id, p.mandate_id,
        p.filing_id, p.official_reference) piece
    WHERE (p.canonical_id, p.alias_id) = (canonical, alias);
$$;
