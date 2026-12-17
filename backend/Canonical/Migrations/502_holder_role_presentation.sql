-- One presentation key for an attestation, whether it corroborates a pair,
-- conflicts with another producer or revises an earlier edition. The original
-- title and both excerpts stay attached to each distinct observation.
CREATE OR REPLACE VIEW ingestion.holder_evidence AS
WITH editions AS NOT MATERIALIZED (
    SELECT p.*, b.source, coalesce(b.edition_order, d.published_on::timestamp) AS edition,
           replace(knowledge.official_holder_role_key(p.authority_role), ', et auprès ', ' et auprès ') AS role_key
    FROM ingestion.official_holder_attestation p
    JOIN ingestion.batch b ON b.id = p.batch_id
    JOIN ingestion.document d ON d.id = b.document_id
)
SELECT p.observation_id, p.batch_id, p.text_id, p.article_id, p.normalized_name, p.authority_role, p.signed_on,
       p.article_excerpt, p.signature_excerpt, p.signature_locator, p.structure_locator, p.title, valid.citations,
       p.identifier_authority, p.role_key
FROM editions p
CROSS JOIN LATERAL (
    SELECT jsonb_agg(citation ORDER BY ordinal) AS citations
    FROM jsonb_array_elements(p.citations) WITH ORDINALITY AS cited(citation, ordinal)
    WHERE NOT EXISTS (
        SELECT FROM editions newer
        WHERE (newer.source, newer.identifier_authority, newer.text_id, newer.article_id)
            = (p.source, p.identifier_authority, p.text_id, p.article_id)
          AND newer.edition > p.edition
          AND ((newer.normalized_name, newer.role_key, newer.signed_on)
                  <> (p.normalized_name, p.role_key, p.signed_on)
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
        WHERE h.observation_id = $1 AND NOT EXISTS (
            SELECT FROM knowledge.holder_statement other
            WHERE (other.identifier_authority, other.text_id, other.article_id) =
                  (h.identifier_authority, h.text_id, h.article_id)
              AND (other.normalized_name, other.role_key, other.signed_on) <>
                  (h.normalized_name, h.role_key, h.signed_on))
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
        SELECT hit.observation_id, w.role_key AS authority, w.text_id AS witness_text, count(*) OVER () AS targets
        FROM witness w
        CROSS JOIN LATERAL knowledge.reconciliation_candidates('public', 'appointment', ARRAY(
            SELECT ROW('attested-role', sha256(convert_to(jsonb_build_array(
                identifier_authority, text_id, signed_on, normalized_name)::text, 'UTF8'))::text)
                ::knowledge.reconciliation_block_key FROM citations
        ), NULL, 21, NULL, NULL, w.signed_on) hit
    ), unique_roles AS MATERIALIZED (
        SELECT a.*, h.authority, h.witness_text, a.observation_id AS appointment_id,
               c.locator AS citation_locator, split_part(a.role, ' auprès ', 1) AS grade,
               count(*) OVER (PARTITION BY a.text_id, a.role) AS competing_appointments
        FROM hits h
        JOIN knowledge.holder_appointment a USING (observation_id)
        JOIN citations c USING (identifier_authority, text_id, signed_on, normalized_name)
        WHERE h.targets <= 20 AND position(' auprès ' IN a.role) > 1
    ), pairs AS (
        SELECT first.subject_id < second.subject_id AS canonical_first, first.subject_id, second.subject_id AS counterpart,
               first.person_observation_id, second.person_observation_id AS counterpart_observation_id,
               first.appointment_id, second.appointment_id AS counterpart_appointment_id,
               first.title, second.title AS counterpart_title, first.text_id, first.witness_text, first.citation_locator,
               count(*) OVER () AS possibilities
        FROM unique_roles AS first
        JOIN unique_roles AS second USING (text_id, article_id, signed_on, grade, citation_locator)
        WHERE first.subject_id <> second.subject_id AND first.role <> second.role
          AND first.competing_appointments = 1 AND second.competing_appointments = 1
          AND first.authority = first.role || ' et ' || substr(second.role, length(second.grade) + 2)
    )
    SELECT least(subject_id, counterpart), greatest(subject_id, counterpart),
           CASE WHEN canonical_first THEN person_observation_id ELSE counterpart_observation_id END,
           CASE WHEN canonical_first THEN counterpart_observation_id ELSE person_observation_id END,
           text_id, witness_text, $1,
           CASE WHEN canonical_first THEN appointment_id ELSE counterpart_appointment_id END,
           CASE WHEN canonical_first THEN counterpart_appointment_id ELSE appointment_id END,
           CASE WHEN canonical_first THEN title ELSE counterpart_title END,
           CASE WHEN canonical_first THEN counterpart_title ELSE title END,
           citation_locator
    FROM pairs
    WHERE possibilities = 1;
$$;

-- Repair previously suspended pairs as well as a witness hidden by a
-- compatible later edition. Leave other identities and the block index alone.
SELECT knowledge.reconcile_holders(ARRAY(
    SELECT normalized_name FROM ingestion.official_holder_attestation
    GROUP BY identifier_authority, text_id, article_id, normalized_name, signed_on
    HAVING count(DISTINCT authority_role) > 1
), 'startup_recheck');
