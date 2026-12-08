-- Evaluate incoming evidence against independent identity links and the incoming
-- documentary batch. The previous projection must not affect its successor.
CREATE FUNCTION read_model.documentary_exclusion_applies(
    first_id uuid, second_id uuid, candidates knowledge.lobbying_documented_identity_link[])
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    first_partners uuid[];
    second_partners uuid[];
BEGIN
    IF NOT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL) THEN
        RETURN false;
    END IF;

    first_partners := ARRAY(SELECT knowledge.identity_exclusion_partners(first_id));
    second_partners := ARRAY(SELECT knowledge.identity_exclusion_partners(second_id));
    IF second_id = ANY(first_partners) OR first_id = ANY(second_partners) THEN
        RETURN true;
    END IF;
    IF cardinality(first_partners) = 0 AND cardinality(second_partners) = 0 THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        WITH RECURSIVE blocked(endpoint_id, visited_id, blocked_id) AS (
            SELECT first_id, second_id, partner FROM unnest(first_partners) AS partner
            UNION ALL
            SELECT second_id, first_id, partner FROM unnest(second_partners) AS partner
        ), reachable(endpoint_id, visited_id) AS (
            SELECT DISTINCT endpoint_id, visited_id FROM blocked
            UNION
            SELECT walk.endpoint_id, neighbor.id
            FROM reachable AS walk
            CROSS JOIN LATERAL (
                SELECT CASE WHEN link.canonical_id = walk.visited_id THEN link.alias_id ELSE link.canonical_id END
                FROM read_model.identity_link_evidence AS link
                WHERE walk.visited_id IN (link.canonical_id, link.alias_id)
                  AND link.method NOT IN ('documented_parliamentary_career', 'lobbying_documented_management', 'lobbying_documented_cabinet')
                UNION ALL
                SELECT CASE WHEN link.canonical_id = walk.visited_id THEN link.alias_id ELSE link.canonical_id END
                FROM unnest(candidates) AS link
                WHERE walk.visited_id IN (link.canonical_id, link.alias_id)
            ) AS neighbor(id)
            WHERE neighbor.id <> walk.endpoint_id AND NOT EXISTS (
                SELECT FROM knowledge.identity_exclusion_partners(walk.visited_id) AS partner WHERE partner = neighbor.id
            )
        )
        SELECT FROM reachable AS walk
        JOIN blocked ON (blocked.endpoint_id, blocked.blocked_id) = (walk.endpoint_id, walk.visited_id)
    );
END;
$$;

CREATE FUNCTION read_model.cabinet_appointment_anchor(subject_id uuid)
RETURNS uuid LANGUAGE sql STABLE STRICT SET jit = off AS $$
    SELECT CASE WHEN count(*) = 1 THEN (array_agg(canonical_id))[1] ELSE subject_id END
    FROM (
        SELECT link.canonical_id FROM read_model.nominal_identity_link_evidence AS link
        WHERE link.alias_id = subject_id
          AND NOT read_model.documentary_exclusion_applies(link.canonical_id, subject_id, '{}')
        UNION
        SELECT proof.canonical_id
        FROM knowledge.government_identity_member AS member
        CROSS JOIN LATERAL read_model.government_identity_proof_evidence_for(member.hatvp_id) AS proof
        WHERE member.alias_id = subject_id
          AND NOT read_model.documentary_exclusion_applies(proof.canonical_id, proof.hatvp_id, '{}')
          AND NOT read_model.documentary_exclusion_applies(proof.canonical_id, proof.jorf_id, '{}')
    ) AS anchors;
$$;

-- Select corroborated documentary evidence for identity resolution.
CREATE FUNCTION knowledge.lobbying_documented_association_candidates()
RETURNS SETOF knowledge.lobbying_documented_identity_link
LANGUAGE sql STABLE SET jit = off AS $$
    WITH publisher AS MATERIALIZED (
        SELECT person.entity_id, person.observation_id AS person_proof, person.normalized_name,
               lower(btrim(name.given_name)) AS given_name, lower(btrim(name.family_name)) AS family_name,
               organization.observation_id AS organization_proof,
               substring(legal.registry_identifiers[1] FROM '^siren:([0-9]{9})$') AS siren,
               position.observation_id AS role_proof, role.normalized_title, former.observation_id AS former_proof,
               coalesce(archive.current_id, archive.entity_id, person.entity_id) AS canonical_id,
               coalesce(archive.current_proof, archive.actor_proof, person.observation_id) AS canonical_proof,
               archive.mandate_proof AS archived_mandate
        FROM knowledge.source_projection AS active
        JOIN read_model.projected_position AS position ON (position.source, position.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS role ON role.observation_id = position.observation_id
        JOIN ingestion.observation AS role_proof ON role_proof.id = position.observation_id
        JOIN ingestion.observation_document AS release ON release.observation_id = position.observation_id
        JOIN ingestion.document AS announcement ON announcement.id = release.document_id
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id
            AND (person.source, person.revision) = (position.source, position.revision)
        JOIN ingestion.person_observation AS name ON name.observation_id = person.observation_id
        JOIN ingestion.observation AS person_proof ON person_proof.id = person.observation_id
        JOIN ingestion.observation_document AS attachment ON attachment.observation_id = person.observation_id
        JOIN ingestion.document AS biography ON biography.id = attachment.document_id
        JOIN read_model.projected_identity AS organization ON organization.entity_id = position.organization_id
            AND (organization.source, organization.revision) = (position.source, position.revision)
        JOIN ingestion.organization_observation AS legal ON legal.observation_id = organization.observation_id
        JOIN ingestion.observation AS legal_proof ON legal_proof.id = organization.observation_id
        JOIN ingestion.observation_document AS filing ON filing.observation_id = legal.observation_id
        JOIN ingestion.document AS registration ON registration.id = filing.document_id
        JOIN read_model.projected_position AS former ON former.person_id = person.entity_id
            AND (former.source, former.revision) = (position.source, position.revision)
        JOIN ingestion.position_observation AS period ON period.observation_id = former.observation_id
        JOIN ingestion.observation AS former_proof ON former_proof.id = former.observation_id
        JOIN ingestion.observation_document AS former_piece ON former_piece.observation_id = former.observation_id
        JOIN ingestion.document AS former_document ON former_document.id = former_piece.document_id
        LEFT JOIN LATERAL (
            SELECT actor.entity_id, actor.observation_id AS actor_proof, term.observation_id AS mandate_proof,
                   current_actor.canonical_id AS current_id, current_actor.canonical_observation_id AS current_proof,
                   count(*) OVER () AS matches
            FROM read_model.hatvp_parliament_actor_proof AS actor
            JOIN read_model.projected_position AS term ON term.person_id = actor.entity_id
            JOIN ingestion.position_observation AS dates ON dates.observation_id = term.observation_id
            JOIN ingestion.observation AS term_proof ON term_proof.id = dates.observation_id
            JOIN ingestion.person_observation AS actor_name ON actor_name.observation_id = actor.observation_id
            JOIN ingestion.organization_observation AS chamber
              ON (chamber.batch_id, chamber.source_entity_id) = (dates.batch_id, dates.organization_key)
            LEFT JOIN read_model.assemblee_identity_link_evidence AS current_actor ON current_actor.alias_id = actor.entity_id
            WHERE period.position_kind = 'parliamentary_mandate' AND actor.source = 'assemblee-archives'
              AND former_proof.source_record_id ~ '^PM[0-9]+$'
              AND actor.actor_key = 'assemblee:person:' || substring(former_document.url
                    FROM '^https://www\.assemblee-nationale\.fr/dyn/deputes/(PA[0-9]{1,6})/fonctions[?]archive=oui$')
              AND term_proof.source_record_id = former_proof.source_record_id
              AND lower(btrim(actor_name.given_name)) = lower(btrim(name.given_name))
              AND lower(btrim(actor_name.family_name)) = lower(btrim(name.family_name))
              AND (term.source, term.document_id) = (actor.source, actor.document_id)
              AND dates.position_kind = 'parliamentary_mandate' AND chamber.organization_kind = 'parliamentary_chamber'
              AND dates.temporal_status = 'ended' AND NOT dates.temporal_conflict
              AND (dates.effective_from, dates.effective_to) = (period.effective_from, period.effective_to)
              AND term_proof.assertion_kind = 'official_record'
        ) AS archive ON archive.matches = 1
        WHERE active.source = 'documented-transitions'
          AND role.position_kind IN ('association_governance', 'association_management')
          AND (period.position_kind = 'ministerial_office' OR archive.entity_id IS NOT NULL)
          AND role.normalized_title <> '' AND person.normalized_name <> ''
          AND period.temporal_status = 'ended' AND NOT role.temporal_conflict AND NOT period.temporal_conflict
          AND period.effective_to < role.effective_from
          AND role_proof.assertion_kind = 'official_record' AND person_proof.assertion_kind = 'official_record'
          AND former_proof.assertion_kind = 'official_record' AND legal_proof.assertion_kind = 'declaration'
          AND cardinality(legal.registry_identifiers) = 1 AND legal.invalid_siret IS NOT TRUE
          AND legal.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
          AND announcement.id <> biography.id AND registration.id NOT IN (announcement.id, biography.id)
          AND announcement.published_on IS NOT NULL AND registration.url LIKE '%.pdf' AND biography.url LIKE '%.pdf'
          AND announcement.url ~ '^https://[^/]+/'
          AND split_part(announcement.url, '/', 3) = split_part(registration.url, '/', 3)
          AND split_part(announcement.url, '/', 3) = split_part(biography.url, '/', 3)
          AND announcement.url = ANY (person_proof.document_references)
    ), matching AS (
        SELECT publisher.canonical_id, person.entity_id AS alias_id, publisher.siren,
               publisher.canonical_proof, person.observation_id AS alias_proof,
               publisher.organization_proof, organization.observation_id AS registry_organization,
               publisher.role_proof, position.observation_id AS registry_position,
               publisher.former_proof, publisher.person_proof, publisher.archived_mandate, role.position_kind
        FROM publisher
        JOIN read_model.projected_identity AS organization ON organization.source = 'lobbying'
            AND organization.source_entity_id = 'lobbying:org:SIREN:' || publisher.siren
        JOIN ingestion.organization_observation AS legal ON legal.observation_id = organization.observation_id
        JOIN ingestion.observation AS organization_proof ON organization_proof.id = legal.observation_id
        JOIN ingestion.document AS export ON export.id = organization.document_id
        JOIN knowledge.source_projection AS active ON (active.source, active.revision) = (organization.source, organization.revision)
        JOIN read_model.projected_position AS position ON position.organization_id = organization.entity_id
            AND (position.source, position.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS role ON role.observation_id = position.observation_id
        JOIN ingestion.observation AS role_proof ON role_proof.id = role.observation_id
        JOIN read_model.projected_identity AS person ON person.entity_id = position.person_id
            AND (person.source, person.revision) = (active.source, active.revision)
            AND person.normalized_name = publisher.normalized_name
        JOIN ingestion.person_observation AS name ON name.observation_id = person.observation_id
            AND lower(btrim(name.given_name)) = publisher.given_name
            AND lower(btrim(name.family_name)) = publisher.family_name
        JOIN ingestion.observation AS person_proof ON person_proof.id = person.observation_id
        WHERE export.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND legal.registry_identifiers = ARRAY['siren:' || publisher.siren]
          AND legal.organization_kind = 'registered_interest_organization'
          AND role.normalized_title = publisher.normalized_title
          AND organization_proof.assertion_kind = 'declaration' AND role_proof.assertion_kind = 'declaration'
          AND person_proof.assertion_kind = 'declaration' AND person_proof.source_record_id = role_proof.source_record_id
          AND person_proof.locator = role_proof.locator
          AND organization_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND ((role.position_kind = 'registered_management' AND role_proof.locator ~ '\.dirigeants\[[0-9]+\]$')
            OR (role.position_kind = 'lobbying_representative' AND role_proof.locator ~ '\.collaborateurs\[[0-9]+\]$'))
          AND regexp_replace(role_proof.locator, '\.(dirigeants|collaborateurs)\[[0-9]+\]$', '') = organization_proof.locator
    ), parliamentary AS (
        SELECT publisher.*, count(*) OVER (PARTITION BY entity_id) AS matches
        FROM publisher WHERE archived_mandate IS NOT NULL
    )
    SELECT canonical_id, alias_id, siren, canonical_proof AS canonical_observation_id,
           alias_proof AS alias_observation_id, organization_proof AS publisher_organization_observation_id,
           registry_organization AS registry_organization_observation_id, role_proof AS publisher_position_observation_id,
           registry_position AS registry_position_observation_id, former_proof AS former_position_observation_id,
           person_proof AS publisher_person_observation_id, archived_mandate AS archived_mandate_observation_id,
           position_kind AS registry_role_kind, NULL::bigint AS cabinet_decision_observation_id
    FROM matching
    UNION ALL
    SELECT canonical_id, entity_id, siren, canonical_proof, person_proof, organization_proof, NULL,
           role_proof, NULL, former_proof, person_proof, archived_mandate, NULL, NULL
    FROM parliamentary WHERE matches = 1;
$$;

CREATE FUNCTION knowledge.lobbying_documented_cabinet_candidates()
RETURNS SETOF knowledge.lobbying_documented_identity_link
LANGUAGE sql STABLE SET jit = off AS $$
    WITH reports AS MATERIALIZED (
        SELECT person.entity_id, person.observation_id AS person_proof, person.normalized_name,
               lower(btrim(name.given_name)) AS given_name, lower(btrim(name.family_name)) AS family_name,
               former.observation_id AS cabinet_role, dates.effective_from,
               later.observation_id AS confirmed_role, enterprise.observation_id AS enterprise_proof,
               substring(legal.registry_identifiers[1] FROM '^siren:([0-9]{9})$') AS siren,
               former_proof.document_references
        FROM knowledge.source_projection AS active
        JOIN read_model.projected_position AS former
            ON (former.source, former.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS dates ON dates.observation_id = former.observation_id
        JOIN ingestion.observation AS former_proof ON former_proof.id = former.observation_id
        JOIN ingestion.observation_document AS opinion_link ON opinion_link.observation_id = former.observation_id
        JOIN ingestion.document AS opinion ON opinion.id = opinion_link.document_id
        JOIN read_model.projected_identity AS person ON person.entity_id = former.person_id
            AND (person.source, person.revision) = (active.source, active.revision)
        JOIN ingestion.person_observation AS name ON name.observation_id = person.observation_id
        JOIN read_model.projected_position AS later ON later.person_id = person.entity_id
            AND (later.source, later.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS role ON role.observation_id = later.observation_id
        JOIN ingestion.observation AS report ON report.id = later.observation_id
        JOIN ingestion.observation_document AS linked ON linked.observation_id = later.observation_id
        JOIN ingestion.document AS report_document ON report_document.id = linked.document_id
        JOIN read_model.projected_identity AS enterprise ON enterprise.entity_id = later.organization_id
            AND (enterprise.source, enterprise.revision) = (active.source, active.revision)
        JOIN ingestion.organization_observation AS legal ON legal.observation_id = enterprise.observation_id
        WHERE active.source = 'documented-transitions'
          AND dates.position_kind = 'ministerial_cabinet' AND dates.temporal_status = 'ended'
          AND NOT dates.temporal_conflict AND dates.effective_from < dates.effective_to
          AND role.position_kind = 'institutional_relations' AND role.temporal_status = 'observed_current'
          AND NOT role.temporal_conflict AND opinion.id <> report_document.id
          AND opinion.url ~ '^https://www\.hatvp\.fr/wordpress/wp-content/uploads/'
          AND report_document.url ~ '^https://www\.assemblee-nationale\.fr/dyn/[0-9]+/rapports/'
          AND role.effective_from IS NULL AND role.effective_to IS NULL
          AND report.observed_on = report_document.published_on AND report.observed_on > dates.effective_to
          AND former_proof.assertion_kind = 'official_record' AND report.assertion_kind = 'official_record'
          AND legal.sector = 'private' AND legal.invalid_siret IS NOT TRUE
          AND cardinality(legal.registry_identifiers) = 1 AND legal.registry_identifiers[1] ~ '^siren:[0-9]{9}$'
    ), matches AS (
        SELECT anchor.entity_id AS canonical_id, anchor_identity.observation_id AS canonical_observation_id,
               appointment.observation_id AS decision_proof, reports.*,
               registry_person.entity_id AS registry_person, registry_person.observation_id AS registry_person_proof,
               registry.observation_id AS registry_proof, registry_role.observation_id AS registry_role_proof,
               count(*) OVER (PARTITION BY reports.entity_id) AS report_matches,
               count(*) OVER (PARTITION BY appointment.subject_id) AS appointment_matches,
               count(*) OVER (PARTITION BY registry_person.entity_id) AS registry_matches
        FROM reports
        CROSS JOIN LATERAL unnest(reports.document_references) AS reference(url)
        JOIN LATERAL (
            SELECT decision.observation_id, decision.subject_id
            FROM read_model.projected_nominal_decision AS decision
            JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
            JOIN read_model.projected_identity AS person ON person.entity_id = decision.subject_id
            WHERE decision.source = 'jorf'
              AND decision.article_id = substring(reference.url FROM
                    '^https://www\.legifrance\.gouv\.fr/jorf/article_jo/(JORFARTI[0-9]{12})$')
              AND detail.decision_kind = 'nomination' AND detail.effective_on = reports.effective_from
              AND person.source = 'jorf' AND person.normalized_name = reports.normalized_name
        ) AS appointment ON true
        CROSS JOIN LATERAL (SELECT read_model.cabinet_appointment_anchor(appointment.subject_id) AS entity_id) AS anchor
        JOIN read_model.projected_identity AS anchor_identity ON anchor_identity.entity_id = anchor.entity_id
        JOIN read_model.projected_identity AS registry ON registry.source = 'lobbying'
            AND registry.source_entity_id = 'lobbying:org:SIREN:' || reports.siren
        JOIN knowledge.source_projection AS active ON (active.source, active.revision) = (registry.source, registry.revision)
        JOIN ingestion.organization_observation AS declared ON declared.observation_id = registry.observation_id
        JOIN ingestion.document AS registry_export ON registry_export.id = registry.document_id
        JOIN ingestion.observation AS registry_proof ON registry_proof.id = registry.observation_id
        JOIN read_model.projected_position AS registry_role ON registry_role.organization_id = registry.entity_id
            AND (registry_role.source, registry_role.revision) = (active.source, active.revision)
        JOIN ingestion.position_observation AS represented ON represented.observation_id = registry_role.observation_id
        JOIN ingestion.observation AS registry_role_proof ON registry_role_proof.id = registry_role.observation_id
        JOIN read_model.projected_identity AS registry_person ON registry_person.entity_id = registry_role.person_id
            AND (registry_person.source, registry_person.revision) = (active.source, active.revision)
            AND registry_person.normalized_name = reports.normalized_name
        JOIN ingestion.person_observation AS registry_name ON registry_name.observation_id = registry_person.observation_id
            AND lower(btrim(registry_name.given_name)) = reports.given_name
            AND lower(btrim(registry_name.family_name)) = reports.family_name
        JOIN ingestion.observation AS registry_person_proof ON registry_person_proof.id = registry_person.observation_id
        WHERE registry_export.url = 'https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json'
          AND declared.organization_kind = 'registered_interest_organization'
          AND declared.registry_identifiers = ARRAY['siren:' || reports.siren]
          AND represented.position_kind = 'lobbying_representative'
          AND represented.normalized_title ~ '\mrelations institutionnelles\M'
          AND registry_proof.assertion_kind = 'declaration'
          AND registry_role_proof.assertion_kind = 'declaration'
          AND registry_person_proof.assertion_kind = 'declaration'
          AND registry_person_proof.source_record_id = registry_role_proof.source_record_id
          AND registry_person_proof.locator = registry_role_proof.locator
          AND registry_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
          AND registry_role_proof.locator ~ '\.collaborateurs\[[0-9]+\]$'
          AND regexp_replace(registry_role_proof.locator, '\.collaborateurs\[[0-9]+\]$', '') = registry_proof.locator
    ), association_aliases AS MATERIALIZED (
        SELECT alias_id FROM knowledge.lobbying_documented_association_candidates()
    )
    SELECT match.canonical_id, alias.entity_id AS alias_id, match.siren, match.canonical_observation_id,
           alias.person_proof AS alias_observation_id, match.enterprise_proof AS publisher_organization_observation_id,
           match.registry_proof AS registry_organization_observation_id,
           match.confirmed_role AS publisher_position_observation_id,
           match.registry_role_proof AS registry_position_observation_id,
           match.cabinet_role AS former_position_observation_id, match.person_proof AS publisher_person_observation_id,
           NULL::bigint AS archived_mandate_observation_id, 'lobbying_representative'::text AS registry_role_kind,
           match.decision_proof AS cabinet_decision_observation_id
    FROM matches AS match
    CROSS JOIN LATERAL (VALUES (match.entity_id, match.person_proof),
                               (match.registry_person, match.registry_person_proof)) AS alias(entity_id, person_proof)
    WHERE match.report_matches = 1 AND match.appointment_matches = 1 AND match.registry_matches = 1
      -- Association and parliamentary evidence takes precedence for either member of a cabinet pair.
      AND NOT EXISTS (SELECT FROM association_aliases AS existing WHERE existing.alias_id = match.entity_id)
      AND NOT EXISTS (SELECT FROM association_aliases AS existing WHERE existing.alias_id = match.registry_person);
$$;
