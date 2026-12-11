ALTER TABLE knowledge.lobbying_documented_identity_link
    ADD COLUMN cabinet_decision_observation_id bigint REFERENCES ingestion.nominal_decision_observation (observation_id);

-- Keep the existing association and parliamentary rules. Run the cabinet rule
-- against the same source revisions whenever any of its three inputs can change.
ALTER FUNCTION knowledge.refresh_lobbying_documented_identity_links()
    RENAME TO refresh_lobbying_documented_association_links;

CREATE FUNCTION knowledge.refresh_lobbying_documented_cabinet_links() RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    DELETE FROM knowledge.lobbying_documented_identity_link WHERE cabinet_decision_observation_id IS NOT NULL;

    INSERT INTO knowledge.lobbying_documented_identity_link (
        canonical_id, alias_id, siren, canonical_observation_id, alias_observation_id,
        publisher_organization_observation_id, registry_organization_observation_id,
        publisher_position_observation_id, registry_position_observation_id, former_position_observation_id,
        publisher_person_observation_id, registry_role_kind, cabinet_decision_observation_id)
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
        CROSS JOIN LATERAL read_model.resolve_graph_node(appointment.subject_id) AS anchor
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
    )
    SELECT match.canonical_id, alias.entity_id, match.siren, match.canonical_observation_id, alias.person_proof,
           match.enterprise_proof, match.registry_proof, match.confirmed_role, match.registry_role_proof,
           match.cabinet_role, match.person_proof, 'lobbying_representative', match.decision_proof
    FROM matches AS match
    CROSS JOIN LATERAL (VALUES (match.entity_id, match.person_proof),
                               (match.registry_person, match.registry_person_proof)) AS alias(entity_id, person_proof)
    WHERE match.report_matches = 1 AND match.appointment_matches = 1 AND match.registry_matches = 1
      AND NOT EXISTS (
          SELECT FROM knowledge.lobbying_documented_identity_link AS existing
          WHERE existing.alias_id IN (match.entity_id, match.registry_person)
      );
END;
$$;

CREATE FUNCTION knowledge.refresh_lobbying_documented_identity_links() RETURNS void
LANGUAGE plpgsql SET jit = off AS $$
BEGIN
    PERFORM knowledge.refresh_lobbying_documented_association_links();
    PERFORM knowledge.refresh_lobbying_documented_cabinet_links();
END;
$$;

CREATE OR REPLACE FUNCTION read_model.lobbying_documented_proof_visible(link knowledge.lobbying_documented_identity_link)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    archive_person uuid;
    cabinet_subject uuid;
BEGIN
    IF link.cabinet_decision_observation_id IS NOT NULL THEN
        SELECT decision.subject_id INTO cabinet_subject
        FROM read_model.nominal_decision AS decision
        WHERE decision.observation_id = link.cabinet_decision_observation_id
        LIMIT 1;

        IF cabinet_subject IS NULL OR NOT read_model.career_identity_is_current(link.canonical_id)
            OR NOT EXISTS (
                SELECT FROM read_model.identity_document_proof AS subject
                WHERE subject.entity_id = cabinet_subject LIMIT 1
            )
            OR NOT EXISTS (
                SELECT FROM read_model.identity_document_proof AS anchor
                WHERE anchor.entity_id = link.canonical_id AND anchor.observation_id = link.canonical_observation_id
                LIMIT 1
            )
            OR EXISTS (
                SELECT FROM knowledge.identity_evidence AS publisher
                CROSS JOIN LATERAL knowledge.identity_exclusion_partners(publisher.entity_id) AS excluded
                JOIN read_model.projected_position AS registry
                    ON registry.observation_id = link.registry_position_observation_id
                WHERE publisher.observation_id = link.publisher_person_observation_id
                  AND excluded IN (link.canonical_id, registry.person_id)
            )
            OR EXISTS (
                SELECT FROM read_model.projected_position AS registry
                CROSS JOIN LATERAL knowledge.identity_exclusion_partners(registry.person_id) AS excluded
                WHERE registry.observation_id = link.registry_position_observation_id AND excluded = link.canonical_id
            )
        THEN
            RETURN false;
        END IF;
    END IF;
    IF read_model.documentary_role_person(link.former_position_observation_id) IS NULL THEN
        RETURN false;
    END IF;
    IF EXISTS (
        SELECT FROM knowledge.identity_evidence AS publisher
        CROSS JOIN LATERAL knowledge.identity_exclusion_partners(publisher.entity_id) AS excluded
        WHERE publisher.observation_id = link.publisher_person_observation_id AND excluded = link.alias_id
    ) THEN
        RETURN false;
    END IF;
    IF link.archived_mandate_observation_id IS NOT NULL THEN
        archive_person := read_model.documentary_role_person(link.archived_mandate_observation_id);
        IF NOT EXISTS (
                SELECT FROM read_model.hatvp_parliament_actor_proof AS actor
                WHERE actor.entity_id = archive_person AND actor.source = 'assemblee-archives'
            )
            OR EXISTS (SELECT FROM knowledge.identity_exclusion_partners(link.canonical_id) AS excluded WHERE excluded = archive_person)
            OR EXISTS (
                SELECT FROM knowledge.identity_evidence AS publisher
                CROSS JOIN LATERAL knowledge.identity_exclusion_partners(publisher.entity_id) AS excluded
                WHERE publisher.observation_id = link.publisher_person_observation_id
                  AND excluded IN (link.canonical_id, archive_person)
            )
        THEN
            RETURN false;
        END IF;
    END IF;

    RETURN NOT EXISTS (
        SELECT FROM unnest(ARRAY[CASE WHEN link.cabinet_decision_observation_id IS NULL THEN link.canonical_observation_id END,
            link.alias_observation_id,
            link.publisher_person_observation_id, link.publisher_organization_observation_id, link.registry_organization_observation_id,
            link.publisher_position_observation_id, link.registry_position_observation_id, link.former_position_observation_id,
            link.archived_mandate_observation_id]) AS piece(id)
        LEFT JOIN LATERAL (
            SELECT proof.id FROM ingestion.public_observation AS proof
            JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
            JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (batch.source, batch.revision)
            JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (batch.source, batch.revision)
            WHERE proof.id = piece.id
            LIMIT 1
        ) AS current ON true
        WHERE piece.id IS NOT NULL AND current.id IS NULL
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_proof AS
SELECT link.* FROM knowledge.lobbying_documented_identity_link AS link
WHERE read_model.lobbying_documented_proof_visible(link);

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_link_evidence AS
SELECT proof.canonical_id, proof.alias_id, NULL::bigint AS claim_observation_id, NULL::bigint AS decision_observation_id,
       'siren:' || proof.siren AS reference_id, 2 AS rule_version,
       CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
            WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       proof.canonical_observation_id, proof.alias_observation_id, NULL::text AS provider_entity_id
FROM read_model.lobbying_documented_identity_proof AS proof;

CREATE OR REPLACE VIEW read_model.lobbying_documented_identity_documentary_observation AS
SELECT proof.canonical_id, proof.alias_id,
       CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'lobbying_documented_cabinet'
            WHEN proof.registry_role_kind IS NULL THEN 'documented_parliamentary_career'
            ELSE 'lobbying_documented_management' END AS method,
       piece.ordinal, piece.kind, piece.observation_id
FROM read_model.lobbying_documented_identity_proof AS proof
CROSS JOIN LATERAL (VALUES
    (1, CASE WHEN proof.registry_role_kind = 'lobbying_representative' THEN 'lobbying_registry_representation'
             ELSE 'lobbying_registry_management' END, proof.registry_position_observation_id),
    (2, 'lobbying_registry_organization', proof.registry_organization_observation_id),
    (3, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_report_role' ELSE 'publisher_management' END, proof.publisher_position_observation_id),
    (4, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_registry_siren' ELSE 'publisher_siren' END, proof.publisher_organization_observation_id),
    (5, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'cabinet_mobility_opinion' ELSE 'publisher_biography' END, proof.publisher_person_observation_id),
    (6, CASE WHEN proof.cabinet_decision_observation_id IS NOT NULL THEN 'former_ministerial_cabinet'
             WHEN proof.archived_mandate_observation_id IS NULL THEN 'former_ministerial_office'
             ELSE 'assembly_archive_mandate' END, proof.former_position_observation_id),
    (7, 'assembly_actor', CASE WHEN proof.archived_mandate_observation_id IS NOT NULL THEN proof.canonical_observation_id END),
    (8, 'assembly_export_mandate', proof.archived_mandate_observation_id),
    (9, 'appointment', proof.cabinet_decision_observation_id)
) AS piece(ordinal, kind, observation_id)
WHERE piece.observation_id IS NOT NULL;

-- Use raw documentary links for the exclusion walk. Only the public view
-- requires the complete cabinet proof, so that the walk never calls itself.
CREATE FUNCTION read_model.has_complete_cabinet_identity_proof(canonical uuid, alias uuid)
RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off AS $$
DECLARE
    proof knowledge.lobbying_documented_identity_link;
    cabinet_subject uuid;
BEGIN
    SELECT link.* INTO proof
    FROM read_model.lobbying_documented_identity_proof AS link
    WHERE link.canonical_id = canonical AND link.alias_id = alias
      AND link.cabinet_decision_observation_id IS NOT NULL
    LIMIT 1;

    IF NOT FOUND OR read_model.identity_link_excluded(canonical, alias) THEN
        RETURN false;
    END IF;

    SELECT decision.subject_id INTO cabinet_subject
    FROM read_model.projected_nominal_decision AS decision
    WHERE decision.observation_id = proof.cabinet_decision_observation_id;

    IF cabinet_subject <> canonical AND NOT (
        (EXISTS (
            SELECT FROM read_model.nominal_identity_link_evidence AS official
            WHERE official.canonical_id = canonical AND official.alias_id = cabinet_subject LIMIT 1
        ) AND NOT read_model.identity_link_excluded(canonical, cabinet_subject))
        OR read_model.has_complete_government_identity_proof(canonical, cabinet_subject)
    ) THEN
        RETURN false;
    END IF;

    RETURN EXISTS (
        SELECT FROM read_model.lobbying_documented_identity_proof AS companion
        WHERE companion.canonical_id = canonical AND companion.alias_id <> alias
          AND companion.cabinet_decision_observation_id = proof.cabinet_decision_observation_id
          AND companion.registry_position_observation_id = proof.registry_position_observation_id
          AND NOT read_model.identity_link_excluded(companion.canonical_id, companion.alias_id)
        LIMIT 1
    );
END;
$$;

CREATE OR REPLACE VIEW read_model.identity_link AS
SELECT link.*
FROM read_model.identity_link_evidence AS link
WHERE CASE link.method
    WHEN 'government_appointment' THEN read_model.has_complete_government_identity_proof(link.canonical_id, link.alias_id)
    WHEN 'lobbying_documented_cabinet' THEN read_model.has_complete_cabinet_identity_proof(link.canonical_id, link.alias_id)
    ELSE NOT read_model.identity_link_excluded(link.canonical_id, link.alias_id)
END;

SELECT knowledge.refresh_lobbying_documented_identity_links();
