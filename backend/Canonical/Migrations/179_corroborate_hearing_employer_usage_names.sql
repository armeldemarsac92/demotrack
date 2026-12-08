CREATE FUNCTION read_model.mobility_employer_label_key(label text)
RETURNS text LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    -- Unicode whitespace, canonical composition and case are the only equivalences.
    SELECT nullif(normalize(lower(normalize(btrim(regexp_replace($1,
        U&'[\0009-\000D\0020\0085\00A0\1680\2000-\200A\2028\2029\202F\205F\3000]+', ' ', 'g')))
        COLLATE pg_catalog.pg_unicode_fast)), '');
$$;


CREATE INDEX organization_observation_lobbying_usage_label_idx ON ingestion.organization_observation
    (read_model.mobility_employer_label_key(usage_name))
WHERE organization_kind = 'registered_interest_organization' AND usage_name IS NOT NULL;

CREATE INDEX organization_observation_legal_employer_label_idx ON ingestion.organization_observation
    (read_model.mobility_employer_label_key(display_name))
WHERE organization_kind = 'legal_unit';

CREATE OR REPLACE FUNCTION read_model.mobility_report_employer_matches(
    reported_position bigint, reported_organization bigint, planned_organization bigint, legal_organization bigint)
RETURNS boolean LANGUAGE sql STABLE AS $$
    SELECT EXISTS (
        SELECT FROM ingestion.organization_observation AS reported
        JOIN ingestion.organization_observation AS planned ON planned.observation_id = $3
        LEFT JOIN ingestion.organization_observation AS legal ON legal.observation_id = $4
        WHERE reported.observation_id = $2 AND (
            reported.normalized_name = planned.normalized_name
            OR (legal.organization_kind = 'legal_unit' AND legal.normalized_name = planned.normalized_name
                AND legal.acronym = planned.acronym
                AND EXISTS (
                    SELECT FROM ingestion.position_observation AS position
                    WHERE position.observation_id = $1 AND (position.batch_id, position.organization_key) =
                          (reported.batch_id, reported.source_entity_id)
                      AND lower(position.affiliation_organization_label) = lower(legal.acronym)
                )
                AND NOT EXISTS (
                    SELECT FROM ingestion.organization_observation AS rival
                    JOIN ingestion.legal_unit_observation AS checked ON checked.batch_id = rival.batch_id AND checked.outcome = 'checked'
                    JOIN ingestion.batch AS batch ON batch.id = checked.batch_id AND batch.source = 'entreprises'
                    JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
                        (batch.source, checked.siren, batch.revision)
                    JOIN ingestion.public_observation_by_id(rival.observation_id) AS active_proof ON active_proof.batch_id = batch.id
                    WHERE rival.organization_kind = 'legal_unit'
                      AND (rival.acronym = legal.acronym OR rival.normalized_name = lower(legal.acronym))
                      AND rival.registry_identifiers = ARRAY['siren:' || checked.siren]
                      AND rival.registry_identifiers <> legal.registry_identifiers
                ))
            OR (legal.organization_kind = 'legal_unit' AND legal.normalized_name = planned.normalized_name
                AND EXISTS (
                    SELECT FROM ingestion.position_observation AS position
                    JOIN read_model.lobbying_legal_unit_identity_evidence AS registry
                        ON registry.canonical_observation_id = legal.observation_id
                    JOIN ingestion.organization_observation AS registration
                        ON registration.observation_id = registry.alias_observation_id
                        AND read_model.mobility_employer_label_key(registration.usage_name) =
                            read_model.mobility_employer_label_key(position.affiliation_organization_label)
                    WHERE position.observation_id = $1 AND (position.batch_id, position.organization_key) =
                          (reported.batch_id, reported.source_entity_id)
                      AND NOT EXISTS (
                          SELECT FROM ingestion.organization_observation AS rival
                          JOIN ingestion.public_observation_by_id(rival.observation_id) AS active_proof
                              ON (active_proof.batch_id, active_proof.external_id, active_proof.source_record_id) =
                                  (rival.batch_id, rival.source_entity_id, rival.source_entity_id)
                              AND active_proof.assertion_kind = 'declaration' AND active_proof.locator ~ '^\$\.publications\[[0-9]+\]$'
                          WHERE rival.batch_id = registration.batch_id AND rival.observation_id <> registration.observation_id
                            AND rival.organization_kind = 'registered_interest_organization'
                            AND read_model.mobility_employer_label_key(registration.usage_name) IN (
                                read_model.mobility_employer_label_key(rival.usage_name),
                                read_model.mobility_employer_label_key(rival.display_name))
                      )
                      AND NOT EXISTS (
                          -- An accepted registry observation can introduce a rival before it projects.
                          SELECT FROM ingestion.organization_observation AS rival
                          JOIN ingestion.legal_unit_observation AS checked
                              ON checked.batch_id = rival.batch_id AND checked.outcome = 'checked'
                          JOIN ingestion.batch AS batch ON (batch.id, batch.source, batch.publication_scope) =
                              (checked.batch_id, 'entreprises', checked.siren)
                          JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
                              (batch.source, checked.siren, batch.revision)
                          JOIN ingestion.document AS notice ON (notice.id, notice.source) = (batch.document_id, batch.source)
                              AND notice.url = 'https://recherche-entreprises.api.gouv.fr/search?q=' || checked.siren
                          JOIN ingestion.public_observation_by_id(rival.observation_id) AS active_proof
                              ON (active_proof.batch_id, active_proof.external_id, active_proof.source_record_id) =
                                  (rival.batch_id, rival.source_entity_id, rival.source_entity_id)
                              AND active_proof.assertion_kind = 'official_record' AND active_proof.locator = '$.results[0]'
                          WHERE rival.organization_kind = 'legal_unit' AND checked.siren <> registry.siren
                            AND rival.source_entity_id = 'entreprises:siren:' || checked.siren
                            AND rival.registry_identifiers = ARRAY['siren:' || checked.siren]
                            AND rival.invalid_siret IS NOT TRUE
                            AND read_model.mobility_employer_label_key(rival.display_name) =
                                read_model.mobility_employer_label_key(registration.usage_name)
                      )
                ))
        )
    );
$$;

-- Revisit already projected careers whose current report uses a verified usage name.
UPDATE knowledge.dated_appointment_claim AS claim
SET pending = true
WHERE NOT claim.pending AND claim.observation_id IN (
    SELECT (candidate.proof).former_position_observation_id
    FROM knowledge.lobbying_recent_mobility_candidates() AS candidate
    JOIN ingestion.position_observation AS reported ON reported.observation_id = (candidate.proof).publisher_position_observation_id
    JOIN ingestion.organization_observation AS publisher ON publisher.observation_id = (candidate.proof).publisher_organization_observation_id
    JOIN ingestion.organization_observation AS registration ON registration.observation_id = (candidate.proof).registry_organization_observation_id
    JOIN ingestion.organization_observation AS planned ON planned.observation_id = candidate.planned_organization_observation_id
    WHERE candidate.legal_organization_observation_id IS NOT NULL
      AND publisher.normalized_name <> planned.normalized_name
      AND read_model.mobility_employer_label_key(reported.affiliation_organization_label) =
          read_model.mobility_employer_label_key(registration.usage_name)
      AND NOT EXISTS (
          SELECT FROM knowledge.identity_candidate AS decision
          WHERE (decision.claim_observation_id, decision.decision_observation_id) =
                ((candidate.proof).canonical_observation_id, (candidate.proof).alias_observation_id)
            AND decision.method = 'documented_lobbying_career' AND decision.state = 'confirmed'
      )
);
