-- The role and the employer are declared. Only the mandate comes from the chamber.
CREATE OR REPLACE FUNCTION read_model.parliamentary_employer_name(name text, declared boolean)
RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT btrim(regexp_replace(replace(
        CASE WHEN declared THEN regexp_replace(lower(normalize(btrim(name))), ' - député employeur$', '')
             ELSE lower(normalize(btrim(name))) END, '-', ' '), '[[:space:]]+', ' ', 'g'));
$$;

CREATE OR REPLACE FUNCTION read_model.hatvp_employment_date_matches(day date, date_precision text, raw_value text)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT CASE date_precision
        WHEN 'year' THEN day = date_trunc('year', day::timestamp)::date AND raw_value = to_char(day, 'YYYY')
        WHEN 'month' THEN day = date_trunc('month', day::timestamp)::date AND raw_value = to_char(day, 'MM/YYYY')
        WHEN 'day' THEN raw_value = to_char(day, 'DD/MM/YYYY')
        WHEN 'second' THEN left(raw_value, 10) = to_char(day, 'DD/MM/YYYY')
            AND substring(raw_value FROM 11) ~ '^ ([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]$'
        ELSE false
    END;
$$;

CREATE FUNCTION read_model.last_declared_day(day date, date_precision text)
RETURNS date LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT CASE date_precision
        WHEN 'year' THEN (day + interval '1 year')::date - 1
        WHEN 'month' THEN (day + interval '1 month')::date - 1
        ELSE day
    END;
$$;

-- An independently verified legal identity rules out a personal employer.
CREATE FUNCTION read_model.has_company_mandate(employer uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT AS $$
DECLARE
    candidate record;
BEGIN
    IF to_regclass('ingestion.verified_bodacc_mandate') IS NOT NULL THEN
        FOR candidate IN
            SELECT c.position_observation_id, c.batch_id FROM read_model.projected_position AS role
            JOIN ingestion.bodacc_mandate_check AS c ON c.position_observation_id = role.observation_id
            WHERE role.organization_id = employer AND c.outcome = 'confirmed'
        LOOP
            IF EXISTS (
                SELECT FROM ingestion.verified_bodacc_mandate AS verified
                WHERE (verified.position_observation_id, verified.batch_id, verified.organization_id)
                    = (candidate.position_observation_id, candidate.batch_id, employer)
            ) THEN
                RETURN true;
            END IF;
        END LOOP;
    END IF;
    RETURN false;
END;
$$;

CREATE FUNCTION read_model.parliamentary_job(title text)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT lower(btrim(title)) ~ '^(collaborateur|collaboratrice|assistant|assistante) parlementaire( local| locale)?$';
$$;

-- The chamber registers accept more identifiers than the HATVP cross-reference index.
CREATE VIEW read_model.parliament_actor_proof AS
SELECT actor.entity_id, registered.source_entity_id AS actor_key, actor.source, actor.display_name, actor.normalized_name,
       actor.observation_id, proof.locator, d.id AS document_id, d.sha256, d.url, roster.profile_url, proof.source_record_id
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
      actor.source_entity_id ~ '^senat:person:[A-Za-z0-9]{6}$'
      AND proof.locator ~ '^export_sens\.sql#L[0-9]+ \(sen:[A-Za-z0-9]{6}\)$'
      AND right(proof.locator, 12) = '(sen:' || right(actor.source_entity_id, 6) || ')'
  ELSE proof.source_record_id ~ '^PA[0-9]+$' AND actor.source_entity_id = 'assemblee:person:' || proof.source_record_id
      AND proof.locator = 'json/acteur/' || proof.source_record_id || '.json#$.acteur.etatCivil.ident'
  END AND NOT EXISTS (
      SELECT FROM ingestion.withdrawal AS w WHERE w.source = ANY(CASE WHEN b.source = 'senat'
          THEN ARRAY['senat','senat-votes'] ELSE ARRAY['assemblee','assemblee-archives','assemblee-votes'] END)
        AND w.scope = 'observation' AND w.external_id IN (actor.source_entity_id,
            split_part(actor.source_entity_id, ':', 3), 'canonical:person:' || actor.source_entity_id));

CREATE OR REPLACE VIEW read_model.hatvp_parliament_actor_proof AS
SELECT entity_id, actor_key, source, display_name, normalized_name, observation_id, locator,
       document_id, sha256, url, profile_url
FROM read_model.parliament_actor_proof
WHERE CASE WHEN source = 'senat' THEN actor_key ~ '^senat:person:[0-9]{5}[A-Z]$' AND source_record_id = actor_key
           ELSE source_record_id ~ '^PA[0-9]{1,6}$' END;

CREATE INDEX position_professional_batch_idx ON ingestion.position_observation (batch_id, observation_id)
    WHERE position_kind = 'professional' AND read_model.parliamentary_job(title);

CREATE OR REPLACE VIEW read_model.declared_parliamentary_employment AS
WITH activities AS MATERIALIZED (
    SELECT role.observation_id, role.person_id, role.organization_id, detail.batch_id,
           detail.person_key, detail.organization_key, role.source_record_id,
           detail.effective_from AS started_on, detail.effective_from_precision AS started_precision,
           detail.effective_to AS ended_on, detail.effective_to_precision AS ended_precision,
           read_model.last_declared_day(detail.effective_from, detail.effective_from_precision) AS latest_start,
           read_model.last_declared_day(detail.effective_to, detail.effective_to_precision) AS latest_end
    FROM ingestion.current_hatvp_parliament_export AS edition
    JOIN ingestion.document AS published ON published.id = edition.document_id
    JOIN ingestion.position_observation AS detail ON detail.batch_id = edition.batch_id
    JOIN read_model.projected_position AS role ON role.observation_id = detail.observation_id
        AND role.source = 'hatvp' AND role.document_id = edition.document_id
    WHERE detail.position_kind = 'professional'
      AND read_model.parliamentary_job(detail.title)
      AND detail.temporal_status <> 'planned' AND NOT detail.temporal_conflict
      AND role.organization_id IS NOT NULL AND starts_with(detail.person_key, 'hatvp:person:')
      AND starts_with(detail.organization_key, 'hatvp:org:')
      AND detail.effective_from <= (published.collected_at AT TIME ZONE 'UTC')::date
      AND read_model.hatvp_employment_date_matches(detail.effective_from, detail.effective_from_precision, detail.effective_from_raw)
      AND read_model.hatvp_employment_date_matches(detail.effective_to, detail.effective_to_precision, detail.effective_to_raw)
      AND NOT (detail.effective_from = detail.effective_to AND detail.effective_from_precision = 'second'
               AND detail.effective_to_precision = 'second' AND detail.effective_from_raw > detail.effective_to_raw)
      AND NOT EXISTS (
          -- A pending edition could introduce a homonym in the other chamber.
          SELECT FROM ingestion.batch b LEFT JOIN knowledge.source_projection p USING (source)
          WHERE b.source IN ('hatvp', 'assemblee', 'assemblee-archives', 'senat')
            AND b.publication_scope = '' AND b.revision > coalesce(p.revision, 0)
      )
), employments AS MATERIALIZED (
    SELECT activity.*, declarant.observation_id AS declarant_proof, filing.id AS filing_proof,
           organization.observation_id AS organization_proof, name.employer_name
    FROM activities AS activity
    CROSS JOIN LATERAL (
        SELECT locator FROM ingestion.public_observation
        WHERE id = activity.observation_id AND assertion_kind = 'declaration' LIMIT 1
    ) AS proof
    JOIN ingestion.observation AS declaration_key ON (declaration_key.batch_id, declaration_key.external_id)
        = (activity.batch_id, activity.source_record_id) AND starts_with(declaration_key.external_id, 'hatvp:declaration:')
    CROSS JOIN LATERAL (
        SELECT id, external_id, locator FROM ingestion.public_observation
        WHERE id = declaration_key.id AND assertion_kind = 'declaration' LIMIT 1
    ) AS filing
    JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = filing.id
        AND declaration.person_key = activity.person_key AND declaration.declaration_kind IN ('DI', 'DIA')
    JOIN read_model.projected_identity AS declarant ON declarant.entity_id = activity.person_id
        AND declarant.source_entity_id = activity.person_key AND declarant.kind = 'person'
    CROSS JOIN LATERAL (
        SELECT FROM ingestion.public_observation
        WHERE id = declarant.observation_id AND assertion_kind = 'declaration'
          AND (batch_id, source_record_id) = (activity.batch_id, filing.external_id)
          AND locator = filing.locator || '/general/declarant' LIMIT 1
    ) AS declarant_proof
    JOIN read_model.projected_identity AS employer ON employer.entity_id = activity.organization_id
        AND employer.source_entity_id = activity.organization_key AND employer.kind = 'organization'
    CROSS JOIN LATERAL (
        SELECT id FROM ingestion.public_observation
        WHERE id = employer.observation_id AND assertion_kind = 'declaration'
          AND (batch_id, source_record_id) = (activity.batch_id, filing.external_id) LIMIT 1
    ) AS employer_proof
    JOIN ingestion.organization_observation AS organization ON organization.observation_id = employer_proof.id
        AND organization.organization_kind = 'declared_organization'
        AND cardinality(organization.registry_identifiers) = 0 AND organization.invalid_siret IS NOT TRUE
    CROSS JOIN LATERAL (
        SELECT read_model.parliamentary_employer_name(organization.display_name, true) AS employer_name
    ) AS name
    WHERE activity.started_on <= activity.latest_end
      AND starts_with(proof.locator, filing.locator || '/activProfCinqDerniereDto/items[')
      AND name.employer_name <> ''
      AND name.employer_name <> read_model.parliamentary_employer_name(declarant.display_name, false)
), actors AS MATERIALIZED (
    SELECT person.entity_id, person.source, person.observation_id, person.document_id, names.employer_name,
           person.actor_key, split_part(person.actor_key, ':', 3) AS actor_id
    FROM (SELECT DISTINCT employer_name FROM employments) AS names
    JOIN read_model.projected_identity AS candidate ON candidate.kind = 'person'
        AND candidate.source IN ('assemblee', 'assemblee-archives', 'senat')
        AND read_model.parliamentary_employer_name(candidate.display_name, false) = names.employer_name
    CROSS JOIN LATERAL (
        SELECT * FROM read_model.parliament_actor_proof
        WHERE actor_key = candidate.source_entity_id AND entity_id = candidate.entity_id LIMIT 1
    ) AS person
), mandates AS MATERIALIZED (
    SELECT actor.*, mandate.observation_id AS mandate_proof, body.observation_id AS chamber_proof,
           detail.effective_from AS mandate_start, least(detail.effective_to, proof.observed_on) AS mandate_end
    FROM actors AS actor
    CROSS JOIN LATERAL (
        SELECT * FROM read_model.projected_position
        WHERE person_id = actor.entity_id AND document_id = actor.document_id OFFSET 0
    ) AS mandate
    JOIN ingestion.position_observation AS detail ON detail.observation_id = mandate.observation_id
        AND detail.position_kind = 'parliamentary_mandate' AND detail.temporal_status <> 'planned' AND NOT detail.temporal_conflict
    JOIN read_model.projected_identity AS body ON body.entity_id = mandate.organization_id
        AND body.kind = 'organization' AND body.document_id = actor.document_id
    JOIN ingestion.organization_observation AS chamber ON chamber.observation_id = body.observation_id
        AND chamber.organization_kind = 'parliamentary_chamber' AND chamber.sector = 'public'
    CROSS JOIN LATERAL (
        SELECT locator, source_record_id FROM ingestion.public_observation
        WHERE id = body.observation_id AND assertion_kind = 'official_record' LIMIT 1
    ) AS body_proof
    CROSS JOIN LATERAL (
        SELECT locator, source_record_id, observed_on FROM ingestion.public_observation
        WHERE id = mandate.observation_id AND assertion_kind = 'official_record' LIMIT 1
    ) AS proof
    WHERE detail.effective_from <= proof.observed_on
      AND (detail.effective_to IS NULL OR detail.effective_to >= detail.effective_from)
      AND (actor.source <> 'assemblee-archives' OR detail.effective_to <= proof.observed_on)
      AND CASE WHEN actor.source = 'senat' THEN
            chamber.original_type = 'SENAT' AND body.source_entity_id = 'senat:org:senat'
            AND body_proof.locator = 'export_sens.sql#elusen'
            AND mandate.external_id ~ '^senat:position:elusen:[0-9]+:senat:[A-Za-z0-9]{6}$'
            AND right(mandate.external_id, 6) = actor.actor_id
            AND proof.locator ~ '^export_sens\.sql#L[0-9]+ \(elusen:[0-9]+\)$'
            AND substring(proof.locator FROM '\((elusen:[0-9]+)\)$') = 'elusen:' || split_part(mandate.external_id, ':', 4)
      ELSE
            chamber.original_type = 'ASSEMBLEE' AND body_proof.source_record_id ~ '^PO[0-9]+$'
            AND body.source_entity_id = 'assemblee:org:' || body_proof.source_record_id
            AND body_proof.locator = 'json/organe/' || body_proof.source_record_id || '.json#$.organe'
            AND proof.source_record_id ~ '^PM[0-9]+$'
            AND starts_with(proof.locator, 'json/acteur/' || actor.actor_id || '.json#$.acteur.mandats.mandat')
            AND mandate.external_id = 'assemblee:position:' || proof.source_record_id || ':' ||
                body_proof.source_record_id || ':' || actor.actor_id
            AND NOT EXISTS (
                SELECT FROM ingestion.withdrawal w
                WHERE w.source IN ('assemblee', 'assemblee-archives') AND w.scope = 'observation'
                  AND w.external_id = 'assemblee:position:' || proof.source_record_id || ':' || body_proof.source_record_id
            )
      END
), candidates AS MATERIALIZED (
    -- Count every possible employer before requiring overlap for all admissible dates.
    SELECT job.*, min(official.actor_key) OVER matches = max(official.actor_key) OVER matches AS unique_employer,
           official.actor_key, official.entity_id, official.observation_id AS actor_proof, official.source,
           official.mandate_proof, official.chamber_proof, official.mandate_start,
           official.mandate_start <= greatest(job.ended_on, job.started_on)
               AND official.mandate_end >= least(job.latest_start, job.latest_end) AS proven_overlap
    FROM employments AS job JOIN mandates AS official USING (employer_name)
    WHERE official.mandate_start <= job.latest_end AND official.mandate_end >= job.started_on
    WINDOW matches AS (PARTITION BY job.observation_id)
), selected AS (
    SELECT DISTINCT ON (observation_id) * FROM candidates
    WHERE unique_employer AND proven_overlap
    ORDER BY observation_id, (source = 'assemblee-archives'), mandate_start DESC, mandate_proof
)
SELECT job.observation_id, job.person_id, coalesce(current_actor.entity_id, job.entity_id) AS employer_person_id,
       job.actor_proof AS employer_observation_id, job.mandate_proof AS employer_position_observation_id,
       job.organization_id AS employer_organization_id, CASE WHEN job.source = 'senat' THEN 'senat' ELSE 'assemblee' END AS chamber,
       job.started_on, job.started_precision, job.ended_on, job.ended_precision,
       job.declarant_proof AS person_observation_id, job.filing_proof AS declaration_observation_id,
       job.organization_proof AS employer_organization_observation_id,
       coalesce(current_actor.observation_id, job.actor_proof) AS canonical_employer_observation_id,
       job.chamber_proof AS chamber_observation_id
FROM selected job
LEFT JOIN LATERAL (
    SELECT active.entity_id, active.observation_id FROM read_model.current_person_link link
    JOIN read_model.projected_identity active ON active.entity_id = link.canonical_id
    WHERE job.source = 'assemblee-archives' AND link.alias_id = job.entity_id
      AND active.source_entity_id = job.actor_key AND active.source = 'assemblee' LIMIT 1
) AS current_actor ON true
WHERE NOT read_model.has_company_mandate(job.organization_id);
