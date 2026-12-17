ALTER TABLE ingestion.official_holder_attestation
    ADD COLUMN legacy_role_key text,
    ADD COLUMN appointment_roles text[] CHECK (appointment_roles IS NULL OR (
        array_ndims(appointment_roles) = 1 AND array_lower(appointment_roles, 1) = 1
        AND cardinality(appointment_roles) = 2 AND array_position(appointment_roles, NULL) IS NULL
        AND knowledge.official_holder_role_key(appointment_roles[1]) <> ''
        AND knowledge.official_holder_role_key(appointment_roles[2]) <> ''
        AND knowledge.official_holder_role_key(appointment_roles[1]) <>
            knowledge.official_holder_role_key(appointment_roles[2])));

-- Freeze the old comparison key for previously recorded conflicts only.
-- A later incomplete reading has no key and cannot invalidate a known pair.
UPDATE ingestion.official_holder_attestation
SET legacy_role_key = replace(knowledge.official_holder_role_key(authority_role), ', et auprès ', ' et auprès ');

-- Preserve a suspended witness as well as a currently matching one. Only
-- recover the unambiguous mapping of the same official signature. This also
-- covers an identical edition not selected as representative of that record.
-- Every copy still needs its own admissible citations and publication.
WITH verified AS (
    SELECT witness_observation_id, canonical_role, alias_role
    FROM knowledge.official_holder_decision_evidence
    UNION ALL
    SELECT m.witness_observation_id, m.canonical_role, m.alias_role
    FROM ingestion.official_holder_attestation a
    CROSS JOIN LATERAL knowledge.official_holder_attestation_match(a.observation_id) m
), pairs AS (
    SELECT witness_observation_id, ARRAY(
        SELECT knowledge.official_holder_role_key(role)
        FROM unnest(ARRAY[canonical_role, alias_role]) role ORDER BY 1
    ) AS roles FROM verified
), unique_pair AS (
    SELECT identifier_authority, text_id, article_id, signed_on, normalized_name, legacy_role_key, min(roles) AS roles
    FROM pairs JOIN ingestion.official_holder_attestation ON observation_id = witness_observation_id
    GROUP BY identifier_authority, text_id, article_id, signed_on, normalized_name, legacy_role_key
    HAVING count(DISTINCT roles) = 1
)
UPDATE ingestion.official_holder_attestation a SET appointment_roles = p.roles
FROM unique_pair p
WHERE (a.identifier_authority, a.text_id, a.article_id, a.signed_on, a.normalized_name, a.legacy_role_key)
    = (p.identifier_authority, p.text_id, p.article_id, p.signed_on, p.normalized_name, p.legacy_role_key);

-- Earlier full journal imports also validated both offices in ReadOffice
-- before accepting the title, even when the nominations had yet to arrive.
-- Recover those discarded fields once from the former presentation key.
WITH former AS (
    SELECT h.observation_id, string_to_array(h.legacy_role_key, ' et auprès ') AS offices
    FROM ingestion.official_holder_attestation h JOIN ingestion.batch b ON b.id = h.batch_id
    WHERE b.source = 'jorf-attributions' AND h.identifier_authority = 'jorf' AND h.appointment_roles IS NULL
)
UPDATE ingestion.official_holder_attestation a
SET appointment_roles = ARRAY[f.offices[1], split_part(f.offices[1], ' auprès ', 1) || ' auprès ' || f.offices[2]]
FROM former f
WHERE f.observation_id = a.observation_id
  AND cardinality(f.offices) = 2 AND position(' auprès ' IN f.offices[1]) > 1;

-- An explicitly corroborated pair is independent of its order and rendering.
-- The previous presentation key applies only between two legacy records.
CREATE OR REPLACE VIEW ingestion.holder_evidence AS
WITH editions AS NOT MATERIALIZED (
    SELECT p.*, b.source, coalesce(b.edition_order, d.published_on::timestamp) AS edition,
           p.legacy_role_key AS role_key,
           CASE WHEN p.appointment_roles IS NOT NULL THEN ARRAY(
               SELECT knowledge.official_holder_role_key(role)
               FROM unnest(p.appointment_roles) role ORDER BY 1
           ) END AS roles
    FROM ingestion.official_holder_attestation p
    JOIN ingestion.batch b ON b.id = p.batch_id
    JOIN ingestion.document d ON d.id = b.document_id
)
SELECT p.observation_id, p.batch_id, p.text_id, p.article_id, p.normalized_name, p.authority_role, p.signed_on,
       p.article_excerpt, p.signature_excerpt, p.signature_locator, p.structure_locator, p.title, valid.citations,
       p.identifier_authority, p.role_key, p.roles
FROM editions p
CROSS JOIN LATERAL (
    SELECT jsonb_agg(citation ORDER BY ordinal) AS citations
    FROM jsonb_array_elements(p.citations) WITH ORDINALITY AS cited(citation, ordinal)
    WHERE NOT EXISTS (
        SELECT FROM editions newer
        WHERE (newer.source, newer.identifier_authority, newer.text_id, newer.article_id)
            = (p.source, p.identifier_authority, p.text_id, p.article_id)
          AND newer.edition > p.edition
          AND ((newer.normalized_name, newer.signed_on) <> (p.normalized_name, p.signed_on)
               OR coalesce(newer.roles <> p.roles, newer.role_key <> p.role_key)
               OR EXISTS (
                   SELECT FROM jsonb_array_elements(newer.citations) corrected
                   WHERE corrected->>'textId' = citation->>'textId'
                     AND corrected->>'signedAt' <> citation->>'signedAt'))
    )
) valid
WHERE valid.citations IS NOT NULL;

CREATE OR REPLACE VIEW knowledge.holder_statement AS
SELECT h.*
FROM ingestion.holder_evidence h
JOIN ingestion.batch b ON b.id = h.batch_id
JOIN knowledge.published_revision s ON s.visible AND (s.source, s.scope, s.revision) =
                                                     (b.source, b.publication_scope, b.revision)
CROSS JOIN LATERAL (
    SELECT FROM ingestion.public_observation
    WHERE id = h.observation_id AND assertion_kind = 'official_record' AND observed_on >= h.signed_on LIMIT 1
) proof;

CREATE OR REPLACE FUNCTION knowledge.official_holder_attestation_match(witness_id bigint)
RETURNS TABLE (
    claimant_id uuid, subject_id uuid, claim_observation_id bigint, decision_observation_id bigint,
    reference_id text, group_key text, witness_observation_id bigint, canonical_appointment_id bigint,
    alias_appointment_id bigint, canonical_role text, alias_role text, citation_locator text
)
LANGUAGE sql STABLE STRICT ROWS 1 SET jit = off AS $$
    WITH witness AS MATERIALIZED (
        SELECT h.*
        FROM knowledge.holder_statement h
        WHERE h.observation_id = $1 AND h.roles IS NOT NULL AND NOT EXISTS (
            SELECT FROM knowledge.holder_statement other
            WHERE (other.identifier_authority, other.text_id, other.article_id) =
                  (h.identifier_authority, h.text_id, h.article_id)
              AND ((other.normalized_name, other.signed_on) <> (h.normalized_name, h.signed_on)
                   OR coalesce(other.roles <> h.roles, other.role_key <> h.role_key)))
    ), citations AS MATERIALIZED (
        SELECT w.identifier_authority, w.normalized_name, c."textId" AS text_id,
               c."signedAt" AS signed_on, min(c.locator) AS locator
        FROM witness w
        CROSS JOIN LATERAL jsonb_to_recordset(w.citations) AS c("textId" text, "signedAt" date, locator text)
        WHERE NOT EXISTS (
            SELECT FROM knowledge.holder_statement other,
                 jsonb_to_recordset(other.citations) AS r("textId" text, "signedAt" date)
            WHERE (other.identifier_authority, other.text_id, other.article_id, r."textId") =
                  (w.identifier_authority, w.text_id, w.article_id, c."textId")
              AND r."signedAt" <> c."signedAt")
        GROUP BY 1, 2, 3, 4
    ), hits AS MATERIALIZED (
        SELECT hit.observation_id, w.roles, w.text_id AS witness_text, count(*) OVER () AS targets
        FROM witness w
        CROSS JOIN LATERAL knowledge.reconciliation_candidates('public', 'appointment', ARRAY(
            SELECT ROW('attested-role', sha256(convert_to(jsonb_build_array(
                identifier_authority, text_id, signed_on, normalized_name)::text, 'UTF8'))::text)
                ::knowledge.reconciliation_block_key FROM citations
        ), NULL, 21, NULL, NULL, w.signed_on) hit
    ), unique_roles AS MATERIALIZED (
        SELECT a.*, h.witness_text, a.observation_id AS appointment_id,
               c.locator AS citation_locator,
               count(*) OVER (PARTITION BY a.text_id, a.role) AS competing_appointments
        FROM hits h
        JOIN knowledge.holder_appointment a USING (observation_id)
        JOIN citations c USING (identifier_authority, text_id, signed_on, normalized_name)
        WHERE h.targets <= 20 AND a.role = ANY(h.roles)
    ), pairs AS (
        SELECT first.subject_id, second.subject_id AS counterpart,
               first.person_observation_id, second.person_observation_id AS counterpart_observation_id,
               first.appointment_id, second.appointment_id AS counterpart_appointment_id,
               first.title, second.title AS counterpart_title, first.text_id, first.witness_text, first.citation_locator,
               count(*) OVER () AS possibilities
        FROM unique_roles AS first
        JOIN unique_roles AS second USING (text_id, article_id, signed_on, citation_locator)
        WHERE first.subject_id < second.subject_id AND first.role <> second.role
          AND first.competing_appointments = 1 AND second.competing_appointments = 1
    )
    SELECT subject_id, counterpart, person_observation_id, counterpart_observation_id,
           text_id, witness_text, $1, appointment_id, counterpart_appointment_id,
           title, counterpart_title, citation_locator
    FROM pairs WHERE possibilities = 1;
$$;

SELECT knowledge.reconcile_holders(ARRAY(
    SELECT DISTINCT normalized_name FROM ingestion.official_holder_attestation
), 'startup_recheck');
