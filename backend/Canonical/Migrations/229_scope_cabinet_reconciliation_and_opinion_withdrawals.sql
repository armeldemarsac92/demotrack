-- Coordinate trigger installation and queue seeding with running projectors.
SELECT pg_advisory_xact_lock(501794120947239668);
SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));

CREATE FUNCTION knowledge.queue_cabinet_position_members(affected_ids uuid[])
RETURNS void LANGUAGE sql AS $$
    WITH RECURSIVE affected(id) AS (
        SELECT unnest(affected_ids)
        UNION
        SELECT neighbor.id FROM affected
        CROSS JOIN LATERAL (
            SELECT link.alias_id AS id FROM knowledge.identity_publication_link AS link WHERE link.canonical_id = affected.id
            UNION
            SELECT link.canonical_id FROM knowledge.identity_publication_link AS link WHERE link.alias_id = affected.id
        ) AS neighbor
    ), appointments AS MATERIALIZED (
        SELECT DISTINCT decision.decision_observation_id
        FROM affected
        JOIN knowledge.identity_candidate AS decision
            ON decision.subject_id = affected.id OR decision.claimant_id = affected.id
        WHERE (decision.method, decision.rule_version) = ('nominal_document', 2)
          AND decision.state IN ('confirmed', 'ambiguous')
    ), people AS (
        SELECT id FROM affected
        UNION
        SELECT member.person_id FROM affected
        JOIN read_model.cabinet_position_corroboration AS member ON member.anchor_id = affected.id
        UNION
        SELECT signed.claimant_id FROM appointments
        JOIN knowledge.signed_cabinet_appointment_candidate AS signed USING (decision_observation_id)
        UNION
        SELECT member.person_id FROM appointments
        JOIN read_model.cabinet_position_corroboration AS member ON member.appointment_id = appointments.decision_observation_id
    )
    INSERT INTO knowledge.cabinet_position_corroboration_recheck (person_id)
    SELECT person.id FROM people
    JOIN knowledge.identity AS person ON person.id = people.id
    WHERE person.source = 'hatvp-mobility-opinions' AND person.kind = 'person'
    ORDER BY person.id
    ON CONFLICT DO NOTHING;
$$;

-- A change to an identity edge can split or join an assignment group even
-- when the supporting appointment and the two position rows stay the same.
CREATE FUNCTION knowledge.queue_cabinet_after_identity_links() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM knowledge.queue_cabinet_position_members(ARRAY(
        SELECT canonical_id FROM changed_identity_links UNION SELECT alias_id FROM changed_identity_links
    ));
    RETURN NULL;
END;
$$;

CREATE TRIGGER queue_cabinet_identity_link_insert AFTER INSERT ON knowledge.identity_publication_link
REFERENCING NEW TABLE AS changed_identity_links FOR EACH STATEMENT
EXECUTE FUNCTION knowledge.queue_cabinet_after_identity_links();

CREATE TRIGGER queue_cabinet_identity_link_delete AFTER DELETE ON knowledge.identity_publication_link
REFERENCING OLD TABLE AS changed_identity_links FOR EACH STATEMENT
EXECUTE FUNCTION knowledge.queue_cabinet_after_identity_links();

-- A previous publication could have missed an identity-only split or join.
INSERT INTO knowledge.cabinet_position_corroboration_recheck (person_id)
SELECT claimant_id FROM knowledge.signed_cabinet_appointment_candidate
UNION
SELECT person_id FROM read_model.cabinet_position_corroboration
ON CONFLICT DO NOTHING;

CREATE FUNCTION knowledge.mobility_opinion_withdrawal_scopes(
    withdrawn_source text, withdrawn_scope text, withdrawn_key text
) RETURNS TABLE (scope text) LANGUAGE sql STABLE STRICT AS $$
    WITH withdrawal_keys AS MATERIALIZED (
        SELECT withdrawn_scope AS scope, withdrawn_key AS external_id
        UNION
        SELECT alias.scope, alias.external_id
        FROM ingestion.observation AS observed
        JOIN ingestion.batch AS batch ON batch.id = observed.batch_id AND batch.source = withdrawn_source
        JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observed.id AND alias.carry_forward
        WHERE withdrawn_scope = 'observation' AND observed.external_id = withdrawn_key
    ), supporting_observations AS MATERIALIZED (
        SELECT observed.id, observed.batch_id
        FROM knowledge.identity_candidate AS candidate
        JOIN ingestion.observation AS observed ON observed.id IN (candidate.claim_observation_id, candidate.decision_observation_id)
        WHERE withdrawn_source = 'hatvp-mobility-opinions' AND candidate.method = 'named_document_citation'
          AND candidate.state <> 'superseded'
        UNION
        SELECT detail.observation_id, detail.batch_id
        FROM read_model.cabinet_position_corroboration AS member
        JOIN ingestion.position_observation AS detail ON detail.observation_id = member.position_observation_id
        WHERE withdrawn_source = 'hatvp-mobility-opinions'
    ), opinions AS MATERIALIZED (
        SELECT batch.id, batch.publication_scope, batch.document_id, projected.source IS NOT NULL AS is_projected
        FROM ingestion.batch AS batch
        LEFT JOIN knowledge.scope_projection AS projected ON (projected.source, projected.scope, projected.revision) =
            (batch.source, batch.publication_scope, batch.revision)
        WHERE withdrawn_source = 'hatvp-mobility-opinions' AND batch.source = withdrawn_source
          AND batch.publication_scope <> ''
          AND (projected.source IS NOT NULL OR EXISTS (SELECT FROM supporting_observations WHERE batch_id = batch.id))
    ), catalogue AS MATERIALIZED (
        -- Use the published edition even when a newer catalogue awaits projection.
        SELECT entry.id, entry.external_id, entry.source_record_id, opinion.opinion_on,
               replace(upper(opinion.opinion_number COLLATE "C"), '-A-', '-') AS number,
               batch.document_id
        FROM knowledge.source_projection AS published
        JOIN ingestion.batch AS batch ON (batch.source, batch.revision, batch.publication_scope) =
            (published.source, published.revision, '')
        JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.batch_id = batch.id
        JOIN ingestion.observation AS entry ON entry.id = opinion.observation_id
        WHERE withdrawn_source = 'ethics' AND published.source = withdrawn_source
          AND opinion.category IN ('Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)', 'Création / reprise d''entreprise')
    ), changed_catalogue_keys AS (
        SELECT DISTINCT entry.opinion_on, entry.number
        FROM catalogue AS entry CROSS JOIN withdrawal_keys AS key
        WHERE (key.scope = 'document' AND EXISTS (
               SELECT FROM ingestion.withdrawn_document AS document
               WHERE (document.id, document.withdrawal_key) = (entry.document_id, key.external_id)
           ))
           OR (key.scope = 'observation' AND key.external_id IN (entry.external_id, entry.source_record_id))
           OR EXISTS (
               SELECT FROM ingestion.observation_withdrawal_key AS alias
               WHERE alias.observation_id = entry.id AND (alias.scope, alias.external_id) = (key.scope, key.external_id)
           )
    )
    SELECT opinion.publication_scope
    FROM opinions AS opinion CROSS JOIN withdrawal_keys AS key
    WHERE key.scope = 'document' AND (
        key.external_id = opinion.publication_scope
        OR EXISTS (
            SELECT FROM ingestion.withdrawn_document AS document
            WHERE (document.id, document.withdrawal_key) = (opinion.document_id, key.external_id)
        )
    )
    UNION
    SELECT opinion.publication_scope
    FROM opinions AS opinion
    JOIN ingestion.observation AS observed ON observed.batch_id = opinion.id
    CROSS JOIN withdrawal_keys AS key
    WHERE (opinion.is_projected OR EXISTS (SELECT FROM supporting_observations WHERE id = observed.id))
      AND (
          (key.scope = 'observation' AND key.external_id IN (observed.external_id, observed.source_record_id))
          OR EXISTS (
              SELECT FROM ingestion.observation_withdrawal_key AS alias
              WHERE alias.observation_id = observed.id AND (alias.scope, alias.external_id) = (key.scope, key.external_id)
          )
      )
    UNION
    -- Removing a catalogue duplicate can enable a citation to a different PDF
    -- with the same official number and decision date.
    SELECT entry.external_id
    FROM catalogue AS entry JOIN changed_catalogue_keys USING (opinion_on, number);
$$;
