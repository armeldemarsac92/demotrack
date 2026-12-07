CREATE TABLE read_model.projected_declared_parliamentary_employment (
    observation_id bigint PRIMARY KEY REFERENCES ingestion.position_observation (observation_id),
    person_id uuid NOT NULL REFERENCES knowledge.identity (id),
    person_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    declaration_observation_id bigint NOT NULL REFERENCES ingestion.declaration_observation (observation_id),
    employer_organization_id uuid NOT NULL REFERENCES knowledge.identity (id),
    employer_organization_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    employer_person_id uuid NOT NULL REFERENCES knowledge.identity (id),
    employer_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    canonical_employer_observation_id bigint NOT NULL REFERENCES ingestion.person_observation (observation_id),
    employer_position_observation_id bigint NOT NULL REFERENCES ingestion.position_observation (observation_id),
    chamber_observation_id bigint NOT NULL REFERENCES ingestion.organization_observation (observation_id),
    chamber text NOT NULL CHECK (chamber IN ('assemblee', 'senat')),
    started_on date NOT NULL,
    started_precision text NOT NULL,
    ended_on date NOT NULL,
    ended_precision text NOT NULL,
    CHECK (person_id <> employer_person_id)
);

CREATE INDEX declared_employment_person_idx ON read_model.projected_declared_parliamentary_employment
    (person_id, observation_id);
CREATE INDEX declared_employment_employer_idx ON read_model.projected_declared_parliamentary_employment
    (employer_person_id, observation_id);

CREATE FUNCTION read_model.parliamentary_employer_name(name text, declared boolean)
RETURNS text LANGUAGE sql IMMUTABLE STRICT AS $$
    SELECT btrim(regexp_replace(replace(
        CASE WHEN declared THEN regexp_replace(lower(normalize(btrim(name))), ' - député employeur$', '')
             ELSE lower(normalize(btrim(name))) END, '-', ' '), '[[:space:]]+', ' ', 'g'));
$$;

CREATE FUNCTION read_model.hatvp_employment_date_matches(day date, date_precision text, raw_value text)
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

CREATE FUNCTION read_model.refresh_declared_parliamentary_employment() RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(hashtextextended('demotrack.declared_parliamentary_employment', 0));
    DELETE FROM read_model.projected_declared_parliamentary_employment;

    INSERT INTO read_model.projected_declared_parliamentary_employment (
        observation_id, person_id, person_observation_id, declaration_observation_id, employer_organization_id,
        employer_organization_observation_id, employer_person_id, employer_observation_id, canonical_employer_observation_id,
        employer_position_observation_id, chamber_observation_id, chamber, started_on, started_precision, ended_on, ended_precision
    )
    WITH editions AS MATERIALIZED (
        SELECT projection.source, projection.revision, document.id AS document_id, document.collected_at, provider.chamber
        FROM (VALUES
            ('hatvp', NULL, 'https://www.hatvp.fr/livraison/merge/declarations.xml'),
            ('assemblee', 'assemblee', 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/deputes_senateurs_ministres_legislature/AMO20_dep_sen_min_tous_mandats_et_organes.json.zip'),
            ('assemblee-archives', 'assemblee', 'https://data.assemblee-nationale.fr/static/openData/repository/17/amo/tous_acteurs_mandats_organes_xi_legislature/AMO30_tous_acteurs_tous_mandats_tous_organes_historique.json.zip'),
            ('senat', 'senat', 'https://data.senat.fr/data/senateurs/export_sens.zip')
        ) AS provider(source, chamber, url)
        JOIN knowledge.source_projection AS projection ON projection.source = provider.source
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (projection.source, projection.revision)
        JOIN ingestion.document AS document ON document.id = batch.document_id AND document.url = provider.url
        WHERE batch.publication_scope = ''
    ), activities AS MATERIALIZED (
        SELECT role.observation_id, role.person_id, role.organization_id, detail.batch_id,
               detail.person_key, role.source_record_id, edition.collected_at,
               detail.effective_from AS started_on, detail.effective_from_precision AS started_precision,
               detail.effective_to AS ended_on, detail.effective_to_precision AS ended_precision,
               read_model.career_date_boundary(detail.effective_from, detail.effective_from_precision,
                   detail.effective_from_raw, false) AS earliest_start,
               read_model.career_date_boundary(detail.effective_from, detail.effective_from_precision,
                   detail.effective_from_raw, true) AS latest_start,
               read_model.career_date_boundary(detail.effective_to, detail.effective_to_precision,
                   detail.effective_to_raw, false) AS earliest_end,
               read_model.career_date_boundary(detail.effective_to, detail.effective_to_precision,
                   detail.effective_to_raw, true) AS latest_end
        FROM editions AS edition
        JOIN read_model.projected_position AS role ON (role.source, role.revision, role.document_id)
            = (edition.source, edition.revision, edition.document_id)
        JOIN ingestion.position_observation AS detail ON detail.observation_id = role.observation_id
        WHERE edition.source = 'hatvp' AND detail.position_kind = 'professional'
          AND role.organization_id IS NOT NULL AND starts_with(detail.person_key, 'hatvp:person:')
          AND starts_with(detail.organization_key, 'hatvp:org:')
          AND lower(btrim(detail.title)) ~ '^(collaborateur|collaboratrice|assistant|assistante) parlementaire( local| locale)?$'
          AND detail.temporal_status <> 'planned' AND NOT detail.temporal_conflict
          AND read_model.hatvp_employment_date_matches(detail.effective_from, detail.effective_from_precision,
              detail.effective_from_raw)
          AND read_model.hatvp_employment_date_matches(detail.effective_to, detail.effective_to_precision,
              detail.effective_to_raw)
    ), employments AS MATERIALIZED (
        SELECT activity.*, declarant.observation_id AS declarant_proof, filing.id AS filing_proof,
               organization.observation_id AS organization_proof, name.employer_name,
               least(activity.latest_start, activity.latest_end)::date AS latest_feasible_start,
               greatest(activity.earliest_end, activity.earliest_start)::date AS earliest_feasible_end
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
        JOIN read_model.projected_identity AS declarant ON declarant.entity_id = activity.person_id AND declarant.kind = 'person'
        CROSS JOIN LATERAL (
            SELECT id FROM ingestion.public_observation
            WHERE id = declarant.observation_id AND assertion_kind = 'declaration'
              AND (batch_id, source_record_id) = (activity.batch_id, filing.external_id)
              AND locator = filing.locator || '/general/declarant' LIMIT 1
        ) AS declarant_proof
        JOIN read_model.projected_identity AS employer ON employer.entity_id = activity.organization_id AND employer.kind = 'organization'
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
        WHERE activity.earliest_start <= activity.latest_end
          AND activity.earliest_start::date <= (activity.collected_at AT TIME ZONE 'UTC')::date
          AND starts_with(proof.locator, filing.locator || '/activProfCinqDerniereDto/items[')
          AND name.employer_name <> ''
          AND name.employer_name <> read_model.parliamentary_employer_name(declarant.display_name, false)
    ), official_mandates AS MATERIALIZED (
        SELECT actor.source_entity_id AS actor_key, coalesce(current_actor.entity_id, actor.entity_id) AS employer_id,
               actor.observation_id AS actor_proof, coalesce(current_actor.observation_id, actor.observation_id) AS canonical_proof,
               mandate.observation_id AS mandate_proof, body.observation_id AS chamber_proof,
               edition.chamber, edition.source, read_model.parliamentary_employer_name(actor.display_name, false) AS actor_name,
               detail.effective_from AS mandate_start,
               least(detail.effective_to, mandate_proof.observed_on) AS mandate_end
        FROM editions AS edition
        JOIN read_model.projected_position AS mandate ON (mandate.source, mandate.revision, mandate.document_id)
            = (edition.source, edition.revision, edition.document_id)
        JOIN ingestion.position_observation AS detail ON detail.observation_id = mandate.observation_id
            AND detail.position_kind = 'parliamentary_mandate' AND detail.temporal_status <> 'planned' AND NOT detail.temporal_conflict
        JOIN read_model.projected_identity AS body ON body.entity_id = mandate.organization_id AND body.kind = 'organization'
            AND (body.source, body.revision, body.document_id) = (edition.source, edition.revision, edition.document_id)
        JOIN ingestion.organization_observation AS chamber ON chamber.observation_id = body.observation_id
            AND chamber.organization_kind = 'parliamentary_chamber' AND chamber.sector = 'public'
        JOIN read_model.projected_identity AS actor ON actor.entity_id = mandate.person_id AND actor.kind = 'person'
            AND (actor.source, actor.revision, actor.document_id) = (edition.source, edition.revision, edition.document_id)
        CROSS JOIN LATERAL (
            SELECT locator, source_record_id FROM ingestion.public_observation
            WHERE id = actor.observation_id AND assertion_kind = 'official_record' LIMIT 1
        ) AS actor_proof
        CROSS JOIN LATERAL (
            SELECT locator, source_record_id FROM ingestion.public_observation
            WHERE id = body.observation_id AND assertion_kind = 'official_record' LIMIT 1
        ) AS body_proof
        CROSS JOIN LATERAL (
            SELECT locator, source_record_id, observed_on FROM ingestion.public_observation
            WHERE id = mandate.observation_id AND assertion_kind = 'official_record' LIMIT 1
        ) AS mandate_proof
        LEFT JOIN knowledge.assemblee_identity_link AS identity_link ON identity_link.alias_observation_id = actor.observation_id
        LEFT JOIN read_model.projected_identity AS current_actor ON current_actor.entity_id = identity_link.canonical_id
            AND current_actor.observation_id = identity_link.canonical_observation_id
            AND EXISTS (SELECT FROM ingestion.public_observation AS public_actor WHERE public_actor.id = current_actor.observation_id)
        WHERE edition.chamber IS NOT NULL
          AND EXISTS (SELECT FROM employments WHERE employer_name = read_model.parliamentary_employer_name(actor.display_name, false))
          AND detail.effective_from <= mandate_proof.observed_on
          AND (detail.effective_to IS NULL OR detail.effective_to >= detail.effective_from)
          AND (edition.source <> 'assemblee-archives' OR detail.effective_to <= mandate_proof.observed_on)
          AND CASE edition.chamber WHEN 'assemblee' THEN
                actor.source_entity_id = 'assemblee:person:' || actor_proof.source_record_id
                AND actor_proof.source_record_id ~ '^PA[0-9]+$'
                AND actor_proof.locator = 'json/acteur/' || actor_proof.source_record_id || '.json#$.acteur.etatCivil.ident'
                AND chamber.original_type = 'ASSEMBLEE' AND body_proof.source_record_id ~ '^PO[0-9]+$'
                AND body.source_entity_id = 'assemblee:org:' || body_proof.source_record_id
                AND body_proof.locator = 'json/organe/' || body_proof.source_record_id || '.json#$.organe'
                AND mandate_proof.source_record_id ~ '^PM[0-9]+$'
                AND starts_with(mandate_proof.locator,
                    'json/acteur/' || actor_proof.source_record_id || '.json#$.acteur.mandats.mandat')
                AND mandate.external_id = 'assemblee:position:' || mandate_proof.source_record_id || ':' ||
                    body_proof.source_record_id || ':' || actor_proof.source_record_id
                AND NOT EXISTS (
                    SELECT FROM ingestion.withdrawal AS withdrawal
                    WHERE withdrawal.source IN ('assemblee', 'assemblee-archives') AND withdrawal.scope = 'observation'
                      AND withdrawal.external_id IN (actor.source_entity_id, actor_proof.source_record_id,
                          'assemblee:position:' || mandate_proof.source_record_id || ':' || body_proof.source_record_id)
                )
            WHEN 'senat' THEN
                actor.source_entity_id ~ '^senat:person:[A-Za-z0-9]{6}$'
                AND actor_proof.locator ~ '^export_sens\.sql#L[0-9]+ \(sen:[A-Za-z0-9]{6}\)$'
                AND substring(actor_proof.locator FROM '\((sen:[A-Za-z0-9]{6})\)$')
                    = 'sen:' || right(actor.source_entity_id, 6)
                AND chamber.original_type = 'SENAT' AND body.source_entity_id = 'senat:org:senat'
                AND body_proof.locator = 'export_sens.sql#elusen'
                AND mandate.external_id ~ '^senat:position:elusen:[0-9]+:senat:[A-Za-z0-9]{6}$'
                AND right(mandate.external_id, 6) = right(actor.source_entity_id, 6)
                AND mandate_proof.locator ~ '^export_sens\.sql#L[0-9]+ \(elusen:[0-9]+\)$'
                AND substring(mandate_proof.locator FROM '\((elusen:[0-9]+)\)$')
                    = 'elusen:' || split_part(mandate.external_id, ':', 4)
            ELSE false END
    ), candidates AS MATERIALIZED (
        SELECT employment.observation_id, official.*,
               official.mandate_start <= employment.earliest_feasible_end
                   AND official.mandate_end >= employment.latest_feasible_start AS proven_overlap
        FROM employments AS employment
        JOIN official_mandates AS official ON official.actor_name = employment.employer_name
            AND official.mandate_start <= employment.latest_end::date
            AND official.mandate_end >= employment.earliest_start::date
    ), unique_employers AS (
        -- Count possible matches before testing whether the dates prove the overlap.
        SELECT observation_id FROM candidates GROUP BY observation_id HAVING count(DISTINCT actor_key) = 1
    )
    SELECT DISTINCT ON (employment.observation_id)
           employment.observation_id, employment.person_id, employment.declarant_proof, employment.filing_proof,
           employment.organization_id, employment.organization_proof, candidate.employer_id, candidate.actor_proof,
           candidate.canonical_proof, candidate.mandate_proof, candidate.chamber_proof, candidate.chamber,
           employment.started_on, employment.started_precision, employment.ended_on, employment.ended_precision
    FROM employments AS employment
    JOIN unique_employers USING (observation_id)
    JOIN candidates AS candidate USING (observation_id)
    WHERE candidate.proven_overlap AND candidate.employer_id <> employment.person_id
    ORDER BY employment.observation_id, (candidate.source = 'assemblee-archives'), candidate.mandate_start DESC,
             candidate.mandate_proof;
END;
$$;

CREATE VIEW read_model.declared_parliamentary_employment AS
SELECT employment.observation_id, employment.person_id, employment.employer_person_id, employment.employer_observation_id,
       employment.employer_position_observation_id, employment.employer_organization_id, employment.chamber,
       employment.started_on, employment.started_precision, employment.ended_on, employment.ended_precision
FROM read_model.projected_declared_parliamentary_employment AS employment
WHERE NOT EXISTS (
    -- A pending edition may replace a proof or introduce another parliamentary employer with the same name.
    SELECT FROM ingestion.source AS accepted
    LEFT JOIN knowledge.source_projection AS published ON published.source = accepted.key
    WHERE accepted.key IN ('hatvp', 'assemblee', 'assemblee-archives', 'senat')
      AND accepted.revision <> coalesce(published.revision, 0)
) AND NOT EXISTS (
    SELECT FROM unnest(ARRAY[employment.observation_id, employment.person_observation_id,
        employment.declaration_observation_id, employment.employer_organization_observation_id,
        employment.employer_observation_id, employment.canonical_employer_observation_id,
        employment.employer_position_observation_id, employment.chamber_observation_id]) AS proof(id)
    LEFT JOIN LATERAL (
        SELECT id FROM ingestion.public_observation AS visible WHERE visible.id = proof.id LIMIT 1
    ) AS visible ON true
    WHERE visible.id IS NULL
) AND NOT EXISTS (
    -- An independently verified legal identity contradicts the interpretation of a personal employer.
    SELECT FROM read_model.projected_position AS organization_role
    JOIN ingestion.bodacc_mandate_check AS candidate ON candidate.position_observation_id = organization_role.observation_id
        AND candidate.outcome = 'confirmed'
    CROSS JOIN LATERAL (
        SELECT 1 FROM ingestion.verified_bodacc_mandate AS verified
        WHERE (verified.position_observation_id, verified.batch_id) = (candidate.position_observation_id, candidate.batch_id)
          AND verified.organization_id = employment.employer_organization_id LIMIT 1
    ) AS verified
    WHERE organization_role.organization_id = employment.employer_organization_id
);

SELECT read_model.refresh_declared_parliamentary_employment();
