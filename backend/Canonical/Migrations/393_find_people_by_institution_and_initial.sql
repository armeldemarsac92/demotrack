-- A public notice may identify a person and name one organization in the
-- same record. That is a search context, never evidence of employment.
CREATE INDEX projected_organization_record_idx
    ON read_model.projected_identity (source, revision, source_record_id) WHERE kind = 'organization';

CREATE VIEW knowledge.person_notice AS
SELECT person.observation_id, organization.observation_id AS organization_observation_id
FROM read_model.projected_identity AS person
JOIN read_model.projected_identity AS organization ON
    (organization.source, organization.revision, organization.source_record_id) =
    (person.source, person.revision, person.source_record_id)
JOIN knowledge.reconciliation_candidate_evidence AS attested
    ON (attested.observation_id, attested.visibility_scope, attested.target_kind, attested.block_kind) =
       (organization.observation_id, 'public', 'organization', 'attested')
WHERE person.kind = 'person' AND organization.kind = 'organization'
  AND btrim(person.source_record_id) <> ''
  AND NOT EXISTS (
      SELECT FROM read_model.projected_identity AS other
      WHERE other.kind = 'organization' AND other.observation_id <> organization.observation_id
        AND (other.source, other.revision, other.source_record_id) =
            (organization.source, organization.revision, organization.source_record_id)
  );

CREATE OR REPLACE FUNCTION knowledge.candidate_is_current(target text, proof_id bigint, block text,
    nominal_source text DEFAULT NULL, nominal_subject uuid DEFAULT NULL, nominal_date date DEFAULT NULL)
RETURNS boolean LANGUAGE plpgsql STABLE AS $$
DECLARE
    edition record;
BEGIN
    IF target = 'appointment' AND nominal_date IS NOT NULL THEN
        RETURN EXISTS (
            SELECT FROM read_model.nominal_decision AS decision
            WHERE decision.observation_id = proof_id AND decision.decision_kind = 'nomination'
              AND decision.source <> nominal_source AND decision.subject_id <> nominal_subject
              AND decision.published_on <= nominal_date AND (block <> 'appointment-day' OR EXISTS (
                  SELECT FROM ingestion.public_observation AS proof WHERE proof.id = proof_id
              ))
        );
    END IF;
    IF target NOT IN ('organization', 'person', 'concept', 'episode') THEN
        RETURN true;
    END IF;
    SELECT batch.source, batch.publication_scope, batch.revision INTO edition
    FROM ingestion.public_observation AS proof
    JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
    WHERE proof.id = proof_id;
    IF NOT FOUND THEN
        RETURN false;
    ELSIF edition.publication_scope = '' THEN
        IF NOT EXISTS (SELECT FROM knowledge.source_projection AS projection
                       WHERE (projection.source, projection.revision) = (edition.source, edition.revision)) THEN
            RETURN false;
        END IF;
    ELSIF NOT EXISTS (
        SELECT FROM knowledge.published_revision AS published
        WHERE (published.source, published.scope, published.revision) =
              (edition.source, edition.publication_scope, edition.revision) AND published.visible
    ) THEN
        -- A scoped registry observation must independently satisfy the public
        -- register checks. Never grant visibility to its entire batch.
        RETURN target = 'organization' AND EXISTS (
            SELECT FROM read_model.verified_legal_unit_registration AS unit
            WHERE (unit.siren, unit.observation_id) = (edition.publication_scope, proof_id)
        );
    END IF;
    IF target = 'person' AND EXISTS (
        SELECT FROM ingestion.person_observation WHERE observation_id = proof_id
    ) THEN
        RETURN EXISTS (
            SELECT FROM knowledge.person_notice AS notice
            JOIN read_model.identity AS person USING (observation_id)
            JOIN read_model.identity AS organization ON organization.observation_id = notice.organization_observation_id
            WHERE notice.observation_id = proof_id
        );
    END IF;
    IF target = 'organization' THEN
        RETURN EXISTS (SELECT FROM read_model.identity AS identity WHERE identity.observation_id = proof_id);
    END IF;
    RETURN EXISTS (
        SELECT FROM knowledge.position AS endpoints
        CROSS JOIN LATERAL (
            SELECT FROM read_model.position AS position
            WHERE (position.observation_id, position.person_id, position.organization_id) =
                  (endpoints.observation_id, endpoints.person_id, endpoints.organization_id)
            LIMIT 1
        ) AS active
        WHERE endpoints.observation_id = proof_id
    );
END;
$$;

CREATE OR REPLACE FUNCTION knowledge.index_candidates(import_id uuid) RETURNS void LANGUAGE sql AS $$
    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', 'organization', block.kind, block.value,
           CASE WHEN block.kind = 'register' THEN identity.entity_id::text
                ELSE coalesce(verified.siren, identity.entity_id::text) END, org.observation_id
    FROM ingestion.organization_observation AS org
    JOIN read_model.projected_identity AS identity USING (observation_id)
    JOIN ingestion.observation AS observed ON observed.id = org.observation_id
    -- The older stock carries the register check on the scoped batch.
    JOIN ingestion.batch AS batch ON batch.id = org.batch_id
    LEFT JOIN ingestion.legal_unit_observation AS unit
      ON unit.batch_id = batch.id AND unit.siren = batch.publication_scope AND unit.outcome = 'checked'
         AND org.organization_kind = 'legal_unit' AND org.registry_identifiers = ARRAY['siren:' || unit.siren]
    CROSS JOIN LATERAL (
        SELECT CASE WHEN (org.siren_evidence IS NOT NULL OR unit.siren IS NOT NULL)
                         AND observed.assertion_kind = 'official_record' THEN org.registry_identifiers[1] END AS siren,
               org.siren_evidence = 'Register' OR unit.siren IS NOT NULL AS registered
    ) AS verified
    CROSS JOIN LATERAL (
        SELECT 'register', verified.siren WHERE verified.siren IS NOT NULL AND verified.registered
        UNION ALL
        SELECT 'attested', verified.siren WHERE verified.siren IS NOT NULL
        UNION ALL
        SELECT 'name-kind', jsonb_build_array(org.display_name, org.organization_kind)::text
        UNION ALL
        SELECT 'name-kind', jsonb_build_array(former, org.organization_kind)::text
        FROM unnest(org.former_names) AS former
        WHERE verified.siren IS NOT NULL AND verified.registered AND btrim(former) <> ''
        UNION ALL
        SELECT 'name-sector', jsonb_build_array(org.normalized_name, org.sector)::text
        WHERE org.normalized_name <> '' AND org.sector NOT IN ('', 'unknown')
    ) AS block(kind, value)
    WHERE org.batch_id = import_id
    ON CONFLICT DO NOTHING;

    -- Only public positions or the two public identities in a notice can
    -- supply the context. A planned or restricted role never enters this query.
    WITH contexts AS (
        SELECT role.observation_id, position.person_id, position.organization_id,
               role.position_kind, role.title, role.effective_from, proof.document_references
        FROM ingestion.position_observation AS role
        JOIN ingestion.observation AS proof ON proof.id = role.observation_id
        CROSS JOIN LATERAL (
            SELECT person_id, organization_id FROM read_model.projected_position
            WHERE observation_id = role.observation_id LIMIT 1
        ) AS position
        WHERE role.batch_id = import_id AND role.temporal_status <> 'planned'
        UNION ALL
        SELECT notice.observation_id, person.entity_id, organization.entity_id, NULL, NULL, NULL, NULL
        FROM ingestion.person_observation AS detail
        JOIN knowledge.person_notice AS notice USING (observation_id)
        JOIN read_model.projected_identity AS person USING (observation_id)
        JOIN read_model.projected_identity AS organization ON organization.observation_id = notice.organization_observation_id
        WHERE detail.batch_id = import_id
    )
    INSERT INTO knowledge.reconciliation_candidate_evidence
    SELECT 'public', entry.target, entry.kind, entry.value, entry.member, context.observation_id
    FROM contexts AS context
    JOIN read_model.projected_identity AS holder ON holder.entity_id = context.person_id
    JOIN ingestion.person_observation AS person ON person.observation_id = holder.observation_id
    JOIN read_model.projected_identity AS employer ON employer.entity_id = context.organization_id
    JOIN ingestion.organization_observation AS organization ON organization.observation_id = employer.observation_id
    JOIN ingestion.observation AS observed ON observed.id = employer.observation_id
    LEFT JOIN knowledge.reconciliation_candidate_evidence AS attested
      ON (attested.observation_id, attested.visibility_scope, attested.target_kind, attested.block_kind) =
         (employer.observation_id, 'public', 'organization', 'attested')
    -- Pre-390 editions have the normalized full name but may lack its
    -- boundaries. Split the stored tokens only when both field widths agree.
    CROSS JOIN LATERAL (
        SELECT string_to_array(holder.normalized_name, ' ') AS parts,
               regexp_count(normalize(person.given_name), '[[:alnum:]]+') AS n
    ) AS legacy
    CROSS JOIN LATERAL (
        SELECT coalesce(person.normalized_name_parts,
            CASE WHEN legacy.n > 0 AND cardinality(legacy.parts) =
                    legacy.n + regexp_count(normalize(person.family_name), '[[:alnum:]]+')
                 THEN ARRAY[array_to_string(legacy.parts[:legacy.n], ' '),
                            array_to_string(legacy.parts[legacy.n + 1:], ' ')] END) AS parts
    ) AS name
    CROSS JOIN LATERAL (
        SELECT coalesce(attested.representative,
            CASE WHEN observed.assertion_kind = 'official_record' AND organization.sector = 'public'
                      AND organization.organization_kind = 'regional_council'
                      AND cardinality(organization.registry_identifiers) = 1
                      AND organization.registry_identifiers[1] ~ '^insee:region:[0-9]{2}$'
                 THEN organization.registry_identifiers[1] END, employer.entity_id::text) AS institution,
               name.parts[1] AS given, name.parts[2] AS family
    ) AS key
    CROSS JOIN LATERAL (
        VALUES ('concept', 'function', context.position_kind,
                jsonb_build_array(context.position_kind, context.title)::text),
               ('person', 'holder-organization',
                jsonb_build_array(holder.normalized_name, key.institution)::text, holder.entity_id::text),
               ('episode', 'holder-day', CASE WHEN context.effective_from IS NOT NULL
                    THEN jsonb_build_array(holder.normalized_name, context.effective_from)::text END, context.observation_id::text)
        UNION ALL
        SELECT 'episode', 'holder-reference', jsonb_build_array(holder.normalized_name, reference)::text,
               context.observation_id::text
        FROM unnest(context.document_references) AS reference WHERE btrim(reference) <> ''
        UNION ALL
        SELECT 'person', CASE WHEN length(key.given) = 1 THEN 'holder-initial' ELSE 'holder-full' END,
               jsonb_build_array(left(key.given, 1), key.institution, key.family)::text, holder.entity_id::text
        WHERE key.family <> '' AND key.given <> ''
    ) AS entry(target, kind, value, member)
    WHERE entry.value IS NOT NULL AND entry.value <> '' AND holder.normalized_name <> ''
    ON CONFLICT DO NOTHING;
$$;

CREATE OR REPLACE FUNCTION knowledge.select_candidates(mention bigint, target text)
RETURNS TABLE (outcome text, representative text, observation_id bigint, matching_block_kinds text[])
LANGUAGE sql STABLE AS $$
    WITH search AS MATERIALIZED (
        SELECT min(entry.representative) FILTER (WHERE entry.block_kind <> 'register') AS member,
               bool_or(entry.block_kind = 'attested') AS official,
               min(entry.block_value::jsonb ->> 1) FILTER (WHERE entry.block_kind = 'holder-organization') AS employer,
               -- Only a shortened given name may probe different full names.
               array_agg(ROW(CASE entry.block_kind WHEN 'holder-initial' THEN 'holder-full'
                                                   WHEN 'holder-full' THEN 'holder-initial'
                                                   ELSE entry.block_kind END, entry.block_value)::knowledge.reconciliation_block_key
                         ORDER BY (entry.block_kind = 'holder-reference') DESC, entry.block_kind, entry.block_value)
                   FILTER (WHERE entry.block_kind NOT IN ('attested', 'register')) AS blocks
        FROM (
            SELECT representative, block_kind, block_value FROM knowledge.reconciliation_candidate_evidence
            WHERE observation_id = mention AND visibility_scope = 'public' AND target_kind = target
              AND target IN ('organization', 'person', 'concept', 'episode')
              AND knowledge.candidate_is_current(target, mention, NULL)
            -- Exact attestations come first. Keep every restart key in the index,
            -- but never infer uniqueness from an incomplete search of a long citation list.
            ORDER BY block_kind COLLATE "C" LIMIT 33
        ) AS entry
        HAVING count(*) > 0
    ), hits AS MATERIALIZED (
        SELECT hit.* FROM search
        CROSS JOIN LATERAL knowledge.reconciliation_candidates('public', target,
            CASE WHEN search.official
                 THEN ARRAY[ROW('register', search.member)::knowledge.reconciliation_block_key]
                 WHEN cardinality(search.blocks) <= 32 THEN search.blocks END, search.member,
            CASE WHEN search.official THEN 2 ELSE 21 END, NULL, NULL, NULL) AS hit
    ), registrations AS (
        SELECT count(unit.representative) AS anchors FROM (
            SELECT candidate.representative AS key FROM hits AS candidate WHERE NOT (SELECT official FROM search)
            UNION SELECT employer FROM search
        ) AS identity
        LEFT JOIN LATERAL knowledge.reconciliation_candidates('public', 'organization',
            ARRAY[ROW('register', identity.key)::knowledge.reconciliation_block_key],
            NULL, 2, NULL, NULL, NULL) AS unit ON true
        WHERE starts_with(identity.key, 'siren:')
        GROUP BY identity.key
    ), result AS MATERIALIZED (
        SELECT CASE
            WHEN size = 0 THEN 'waiting'
            WHEN search.official THEN CASE WHEN size = 1 THEN 'official' ELSE 'conflict' END
            WHEN size > 20 THEN 'overflow'
            WHEN (SELECT max(anchors) FROM registrations) > 1 THEN 'conflict'
            WHEN (SELECT min(anchors) FROM registrations) = 0 THEN 'waiting'
            ELSE 'candidate' END AS status
        FROM search CROSS JOIN (SELECT count(*) AS size FROM hits) AS total
    )
    SELECT result.status, hit.representative, hit.observation_id, hit.matching_block_kinds
    FROM result LEFT JOIN hits AS hit ON result.status IN ('official', 'candidate')
    ORDER BY ('holder-reference' = ANY(hit.matching_block_kinds)) DESC,
             cardinality(hit.matching_block_kinds) DESC, hit.representative COLLATE "C";
$$;

-- Replace person keys of published batches only. Leave historical
-- documentary decisions, receipts and other visibility scopes untouched.
DELETE FROM knowledge.reconciliation_candidate_evidence
WHERE visibility_scope = 'public' AND target_kind = 'person' AND block_kind = 'holder-organization';
SELECT knowledge.index_candidates(id) FROM knowledge.maintained_batch;
