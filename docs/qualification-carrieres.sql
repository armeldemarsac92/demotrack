-- Quatre registres. Exécuter avant et après le réexamen du même stock.
-- Ne pas sortir les données individuelles, même pour les noms rares.
BEGIN READ ONLY;
SET LOCAL jit = off;
SET LOCAL statement_timeout = '150s';

SELECT i.source, count(*) AS people, count(b.observation_id) AS dated,
       count(*) FILTER (WHERE b.precision = 'day') AS exact_day
FROM read_model.projected_identity i
LEFT JOIN read_model.admitted_origin origin ON origin.observation_id = i.observation_id
LEFT JOIN ingestion.person_birth_date b ON b.observation_id = coalesce(origin.origin_id, i.observation_id)
WHERE i.kind = 'person' GROUP BY i.source ORDER BY i.source;

WITH anchors AS MATERIALIZED (
    SELECT alias_id, (array_agg(DISTINCT canonical_id))[1] AS canonical_id
    FROM read_model.current_person_link GROUP BY alias_id HAVING count(DISTINCT canonical_id) = 1
), people AS MATERIALIZED (
    SELECT i.entity_id, i.normalized_name, coalesce(a.canonical_id, i.entity_id) AS root,
           b.value, b.precision, r.authority, r.identifier
    FROM read_model.projected_identity i
    JOIN ingestion.person_observation p USING (observation_id)
    LEFT JOIN ingestion.person_registration r USING (observation_id)
    LEFT JOIN read_model.admitted_origin o ON o.observation_id = i.observation_id
    LEFT JOIN ingestion.person_birth_date b ON b.observation_id = coalesce(o.origin_id, i.observation_id)
    LEFT JOIN anchors a ON a.alias_id = i.entity_id
    WHERE i.kind = 'person'
    ORDER BY p.normalized_name_parts[2] COLLATE "C", p.normalized_name_parts[1] COLLATE "C", i.entity_id
), pairs AS MATERIALIZED (
    SELECT a.normalized_name, least(a.root, b.root) AS l, greatest(a.root, b.root) AS r,
           a.authority = b.authority AND a.identifier <> b.identifier AS distinct_ids,
           CASE WHEN a.precision = 'day' AND b.precision = 'day'
                THEN CASE WHEN a.value = b.value THEN 'same' ELSE 'different' END
                ELSE 'absent' END AS dates
    FROM people a JOIN people b USING (normalized_name) WHERE a.entity_id < b.entity_id
), roles AS MATERIALIZED (
    SELECT p.root, role.organization_id, d.effective_from AS lo, d.effective_to AS hi
    FROM people p JOIN read_model.projected_position role ON role.person_id = p.entity_id
    JOIN ingestion.position_observation d ON d.observation_id = role.observation_id
), limits AS (
    SELECT root, min(lo) AS first_day, max(hi) AS last_day,
           bool_and(lo IS NOT NULL) AS all_starts, bool_and(hi IS NOT NULL) AS all_ends
    FROM roles GROUP BY root
), overlapping AS (
    SELECT DISTINCT p.l, p.r FROM pairs p
    JOIN roles x ON x.root = p.l JOIN roles y ON y.root = p.r
    WHERE p.l <> p.r AND x.organization_id <> y.organization_id
      AND x.lo IS NOT NULL AND y.lo IS NOT NULL AND x.hi IS NOT NULL AND y.hi IS NOT NULL
      AND greatest(x.lo, y.lo) < least(x.hi, y.hi)
)
SELECT dates, count(*) AS physical, count(*) FILTER (WHERE l = r) AS together,
       count(DISTINCT (l, r)) FILTER (WHERE l <> r) AS separate,
       count(DISTINCT normalized_name) FILTER (WHERE l <> r) AS spellings,
       count(DISTINCT (l, r)) FILTER (WHERE l <> r AND x.root IS NOT NULL AND y.root IS NOT NULL) AS both_roles,
       count(DISTINCT (l, r)) FILTER (WHERE l <> r AND ((x.all_ends AND y.all_starts AND x.last_day < y.first_day)
          OR (y.all_ends AND x.all_starts AND y.last_day < x.first_day))) AS separated_in_time,
       count(DISTINCT (l, r)) FILTER (WHERE l <> r AND ((x.all_ends AND y.all_starts AND y.first_day - x.last_day > 365)
          OR (y.all_ends AND x.all_starts AND x.first_day - y.last_day > 365))) AS separated_one_year,
       count(DISTINCT (l, r)) FILTER (WHERE overlap.l IS NOT NULL) AS simultaneous,
       count(*) FILTER (WHERE distinct_ids) AS distinct_register_numbers
FROM pairs p LEFT JOIN limits x ON x.root = p.l LEFT JOIN limits y ON y.root = p.r
LEFT JOIN overlapping overlap USING (l, r)
GROUP BY dates ORDER BY dates;

SELECT method, state, count(*) AS decisions, count(DISTINCT claimant_id) AS roots, count(DISTINCT subject_id) AS members
FROM knowledge.identity_candidate GROUP BY method, state ORDER BY method, state;

-- Nominations sur deux pièces. Les bornes des fonctions doivent être explicites.
WITH offices AS (
    SELECT p.person_id, o.effective_from AS lo, o.effective_to AS hi, o.normalized_title
    FROM read_model.projected_position p JOIN ingestion.position_observation o USING (observation_id)
    WHERE o.position_kind = 'ministerial_office'
)
SELECT count(DISTINCT (d.claimant_id, d.subject_id)) AS pairs_with_offices,
       count(DISTINCT (d.claimant_id, d.subject_id)) FILTER (WHERE a.normalized_title <> b.normalized_title
           AND (a.lo - b.hi > 365 OR b.lo - a.hi > 365)) AS separated_appointments
FROM knowledge.identity_candidate d
JOIN offices a ON a.person_id = d.claimant_id JOIN offices b ON b.person_id = d.subject_id
WHERE d.method = 'corroborated_person_records' AND d.state = 'confirmed';

-- Contrôle de convergence. Les numéros techniques des observations sont locaux à chaque base.
-- Comparer les UUID, les repères et les pièces de chaque décision encore confirmée.
WITH confirmed AS (
    SELECT d.method, d.claimant_id, d.subject_id, d.reference_id, d.rule_version, d.competition_scope,
           x.kind AS ck, x.external_id AS ce, x.locator AS cl, xp.sha256 AS cs, xp.url AS cu,
           y.kind AS sk, y.external_id AS se, y.locator AS sl, yp.sha256 AS ss, yp.url AS su
    FROM knowledge.identity_candidate d
    JOIN ingestion.observation x ON x.id = d.claim_observation_id
    JOIN ingestion.observation y ON y.id = d.decision_observation_id
    JOIN ingestion.batch bx ON bx.id = x.batch_id JOIN ingestion.batch byy ON byy.id = y.batch_id
    LEFT JOIN ingestion.observation_document dx ON dx.observation_id = x.id
    LEFT JOIN ingestion.observation_document dy ON dy.observation_id = y.id
    JOIN ingestion.document xp ON xp.id = coalesce(dx.document_id, bx.document_id)
    JOIN ingestion.document yp ON yp.id = coalesce(dy.document_id, byy.document_id)
    WHERE d.state = 'confirmed'
)
SELECT method, count(*), md5(string_agg(to_jsonb(row)::text, '|' ORDER BY claimant_id, subject_id)) AS evidence
FROM confirmed row GROUP BY method ORDER BY method;

SELECT count(*) AS links, count(DISTINCT alias_id) AS aliases,
       md5(string_agg(canonical_id || '/' || alias_id, '|' ORDER BY canonical_id, alias_id)) AS ordered_pairs
FROM read_model.current_person_link;
ROLLBACK;

-- Archive V. Reprendre les prédicats du lecteur historique de l’annuaire
-- pour ne pas assimiler un candidat invisible à une entrée publique.
BEGIN READ ONLY;
SET LOCAL jit = off;
SET LOCAL statement_timeout = '150s';

WITH published AS MATERIALIZED (
    SELECT entry.entity_id, entry.observation_id, entry.source, entry.normalized_name
    FROM read_model.projected_identity entry
    JOIN read_model.directory_current_revision edition USING (source, revision)
    WHERE entry.kind = 'person' AND EXISTS (
        SELECT FROM ingestion.public_observation proof
        WHERE proof.id = entry.observation_id AND NOT EXISTS (
            SELECT FROM ingestion.observation_document linked
            JOIN ingestion.withdrawn_document withdrawn ON withdrawn.id = linked.document_id
            WHERE linked.observation_id = proof.id
        ) OFFSET 0
    ) AND read_model.directory_source_proof_is_public(entry)
    AND NOT EXISTS (
        SELECT FROM read_model.directory_alias_candidate alias
        WHERE alias.alias_id = entry.entity_id AND read_model.directory_visible_anchor(alias.alias_id) <> alias.alias_id
        OFFSET 0
    )
    ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
), names AS (
    SELECT p.normalized_name, count(DISTINCT p.entity_id) AS n, count(DISTINCT p.source) AS publishers,
           count(DISTINCT d.text_id) AS acts, count(d.extracted_role_title) AS titles,
           max(d.effective_on) - min(d.effective_on) AS span, count(d.observation_id) AS nominations
    FROM published p
    JOIN ingestion.person_observation i ON i.observation_id = p.observation_id
    LEFT JOIN ingestion.nominal_decision_observation d ON d.batch_id = i.batch_id
        AND d.person_key = i.source_entity_id AND d.decision_kind = 'nomination'
    GROUP BY p.normalized_name
)
SELECT count(*) AS spellings, sum(n) AS entries, sum(n * (n - 1) / 2) AS pairs,
       count(*) FILTER (WHERE n > 1) AS repeated,
       count(*) FILTER (WHERE n > 1 AND publishers = 1) AS single_publisher,
       sum(nominations) AS nominations, count(*) FILTER (WHERE acts >= 2) AS separate_acts,
       count(*) FILTER (WHERE span >= 365) AS at_least_one_year,
       count(*) FILTER (WHERE span >= 365 AND titles >= 2) AS with_titles
FROM names;
ROLLBACK;
