-- The XML snapshot can change for an unrelated filing. The same public native
-- fact still represents its reviewed supports, even under a new observation id.
CREATE OR REPLACE VIEW read_model.secondary_document_position AS
SELECT observation_id, primary_observation_id
FROM (
    SELECT reviewed.id AS observation_id,
           first_value(coalesce(native.observation_id, reviewed.id)) OVER (
               PARTITION BY s.source, s.scope, s.fact_key
               ORDER BY native.observation_id NULLS LAST, s.admitted_at, s.external_id
           ) AS primary_observation_id
    FROM knowledge.document_support s
    JOIN knowledge.scope_projection p ON (p.source, p.scope) = (s.source, s.scope)
    JOIN ingestion.batch b ON (b.source, b.revision) = (p.source, p.revision)
    JOIN ingestion.public_observation reviewed ON (reviewed.batch_id, reviewed.external_id) = (b.id, s.external_id)
    JOIN ingestion.position_observation detail ON detail.observation_id = reviewed.id
    LEFT JOIN LATERAL (
        SELECT origin.observation_id
        FROM ingestion.observation saved
        JOIN knowledge.source_projection current ON current.source = s.source
        JOIN ingestion.batch edition ON (edition.source, edition.revision) = (current.source, current.revision)
        JOIN ingestion.observation same_key ON (same_key.batch_id, same_key.external_id) = (edition.id, saved.external_id)
        CROSS JOIN LATERAL (
            SELECT observation_id, title FROM read_model.supported_position WHERE observation_id = same_key.id LIMIT 1
        ) origin
        JOIN ingestion.position_observation item ON item.observation_id = origin.observation_id
        LEFT JOIN ingestion.organization_observation employer ON (employer.batch_id, employer.source_entity_id)
            = (item.batch_id, item.organization_key)
        WHERE s.reviewed_field_id IS NOT NULL AND saved.id = s.original_observation_id
          AND (item.person_key, same_key.source_record_id) = (detail.person_key, saved.source_record_id)
          AND origin.title = detail.title
          AND employer.display_name IS NOT DISTINCT FROM s.approved ->> 'Organization'
          AND (item.effective_from, item.effective_from_precision, item.effective_to, item.effective_to_precision)
              IS NOT DISTINCT FROM
              (detail.effective_from, detail.effective_from_precision, detail.effective_to, detail.effective_to_precision)
        LIMIT 1
    ) native ON true
    WHERE s.withdrawn_at IS NULL
) ranked
WHERE observation_id <> primary_observation_id;

-- Validate the current filing and declarant independently of the XML row
-- that directly attests the employment, even if its locator has moved.
CREATE OR REPLACE VIEW read_model.declared_parliamentary_employment AS
WITH candidates_by_edition AS MATERIALIZED (
    SELECT edition.batch_id, edition.document_id, item.observation_id, NULL::uuid AS original_employer,
           NULL::bigint AS original_filing, NULL::text AS original_locator
    FROM ingestion.current_hatvp_parliament_export edition
    JOIN ingestion.position_observation item ON item.batch_id = edition.batch_id
    WHERE item.position_kind = 'professional' AND read_model.parliamentary_job(item.title)
    UNION ALL
    SELECT edition.batch_id, support.document_id, proof.id, original.organization_id, filing.id, filing.locator
    FROM ingestion.current_hatvp_parliament_export edition
    JOIN knowledge.document_support support ON support.source = 'hatvp'
        AND support.reviewed_field_id IS NOT NULL AND support.withdrawn_at IS NULL
    JOIN ingestion.document captured ON captured.id = support.document_id AND captured.url = edition.url
    JOIN ingestion.observation origin ON origin.id = support.original_observation_id
    JOIN ingestion.batch published ON (published.id, published.document_id, published.publication_scope)
        = (origin.batch_id, support.document_id, '')
    JOIN ingestion.observation stored ON (stored.batch_id, stored.external_id) = (origin.batch_id, origin.source_record_id)
    CROSS JOIN LATERAL (
        SELECT id, locator FROM ingestion.public_observation WHERE id = stored.id AND kind = 'declaration' LIMIT 1
    ) filing
    JOIN knowledge.position original ON original.observation_id = origin.id
    JOIN ingestion.source_scope scope ON (scope.source, scope.scope) = (support.source, support.scope)
    JOIN ingestion.batch reading ON (reading.source, reading.revision) = (scope.source, scope.revision)
    JOIN ingestion.observation proof ON (proof.batch_id, proof.external_id) = (reading.id, support.external_id)
        AND proof.source_record_id = origin.source_record_id
    JOIN ingestion.observation_document xml ON (xml.observation_id, xml.document_id) = (proof.id, support.document_id)
    WHERE support.approved ->> 'AdditionalField' = proof.locator || '/employeur'
      AND read_model.observation_is_published(proof.id)
      AND EXISTS (SELECT FROM read_model.position WHERE observation_id = proof.id OFFSET 0)
), activities AS MATERIALIZED (
    SELECT role.observation_id, role.person_id, role.organization_id, edition.batch_id,
           detail.batch_id AS activity_batch, proof.locator, edition.original_employer,
           edition.original_filing, edition.original_locator,
           detail.person_key, detail.organization_key, role.source_record_id,
           detail.effective_from AS started_on, detail.effective_from_precision AS started_precision,
           detail.effective_to AS ended_on, detail.effective_to_precision AS ended_precision,
           read_model.last_declared_day(detail.effective_from, detail.effective_from_precision) AS latest_start,
           read_model.last_declared_day(detail.effective_to, detail.effective_to_precision) AS latest_end
    FROM candidates_by_edition AS edition
    JOIN ingestion.document AS published ON published.id = edition.document_id
    JOIN ingestion.position_observation AS detail ON detail.observation_id = edition.observation_id
    JOIN read_model.projected_position AS role ON role.observation_id = detail.observation_id AND role.source = 'hatvp'
    CROSS JOIN LATERAL (
        SELECT locator FROM ingestion.public_observation
        WHERE id = role.observation_id AND assertion_kind = 'declaration' LIMIT 1
    ) AS proof
    WHERE (role.document_id = edition.document_id OR edition.batch_id <> detail.batch_id)
      AND detail.position_kind = 'professional'
      AND read_model.parliamentary_job(detail.title)
      AND detail.temporal_status <> 'planned' AND NOT detail.temporal_conflict
      AND role.organization_id IS NOT NULL AND starts_with(detail.person_key, 'hatvp:person:')
      AND (edition.batch_id <> detail.batch_id OR starts_with(detail.organization_key, 'hatvp:org:'))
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
    SELECT activity.*, declarant.observation_id AS declarant_proof, coalesce(activity.original_filing, filing.id) AS filing_proof,
           organization.observation_id AS organization_proof, name.employer_name
    FROM activities AS activity
    JOIN ingestion.observation AS declaration_key ON (declaration_key.batch_id, declaration_key.external_id)
        = (activity.batch_id, activity.source_record_id) AND starts_with(declaration_key.external_id, 'hatvp:declaration:')
    CROSS JOIN LATERAL (
        SELECT id, external_id, locator FROM ingestion.public_observation
        WHERE id = declaration_key.id AND assertion_kind = 'declaration' LIMIT 1
    ) AS filing
    JOIN ingestion.declaration_observation AS declaration ON declaration.observation_id = filing.id
        AND declaration.person_key = activity.person_key AND declaration.declaration_kind IN ('DI', 'DIA')
    LEFT JOIN ingestion.declaration_observation captured ON captured.observation_id = activity.original_filing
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
          AND (batch_id, source_record_id) = (activity.activity_batch, filing.external_id) LIMIT 1
    ) AS employer_proof
    JOIN ingestion.organization_observation AS organization ON organization.observation_id = employer_proof.id
        AND organization.organization_kind = CASE WHEN activity.activity_batch = activity.batch_id THEN 'declared_organization'
                                                  ELSE 'documented_organization' END
        AND cardinality(organization.registry_identifiers) = 0 AND organization.invalid_siret IS NOT TRUE
    CROSS JOIN LATERAL (
        SELECT read_model.parliamentary_employer_name(organization.display_name, true) AS employer_name
    ) AS name
    WHERE activity.started_on <= activity.latest_end
      AND (activity.original_filing IS NULL OR
           (captured.provider_id, captured.provider_version, captured.person_key, captured.declaration_kind) =
           (declaration.provider_id, declaration.provider_version, declaration.person_key, declaration.declaration_kind))
      AND starts_with(activity.locator, coalesce(activity.original_locator, filing.locator) || '/activProfCinqDerniereDto/items[')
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
WHERE NOT read_model.has_company_mandate(job.organization_id)
  AND NOT coalesce(read_model.has_company_mandate(job.original_employer), false);
