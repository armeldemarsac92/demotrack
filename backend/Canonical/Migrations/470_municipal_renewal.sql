-- A new export renumbers the same filing. Move the check and its three references together,
-- leaving the document, its observed date and the next due date unchanged.
ALTER TABLE ingestion.hatvp_municipal_reference
    DROP CONSTRAINT hatvp_municipal_reference_position_observation_id_fkey,
    ADD FOREIGN KEY (position_observation_id) REFERENCES ingestion.hatvp_municipal_check (position_observation_id) ON UPDATE CASCADE;

CREATE OR REPLACE FUNCTION knowledge.recheck_municipal_proofs() RETURNS trigger
LANGUAGE plpgsql SET jit = off AS $$
DECLARE affected text[];
BEGIN
    IF TG_RELID = 'knowledge.source_projection'::regclass THEN
        -- The position key covers UUID, version, declarant, title, code and dates.
        -- The name of the municipality and filing date are not part of this key.
        WITH current_positions AS MATERIALIZED (
            SELECT * FROM ingestion.current_hatvp_municipal_mandate
        )
        UPDATE ingestion.hatvp_municipal_check AS checked
        SET position_observation_id = current.position_observation_id
        FROM current_positions AS current
        JOIN ingestion.observation AS incoming ON incoming.id = current.position_observation_id
        JOIN ingestion.batch AS previous ON (previous.source, previous.revision) = ('hatvp', OLD.revision)
            AND previous.publication_scope = ''
        JOIN ingestion.document AS origin ON origin.id = previous.document_id
        JOIN ingestion.batch AS next ON next.id = current.batch_id
        JOIN ingestion.document AS edition ON edition.id = next.document_id
            AND (edition.url, edition.version, edition.license) = (origin.url, origin.version, origin.license)
        JOIN ingestion.observation AS prior ON (prior.batch_id, prior.external_id) = (previous.id, current.position_key)
            AND prior.source_record_id = incoming.source_record_id
        JOIN ingestion.position_observation AS role ON role.observation_id = prior.id
            AND role.municipality_code = current.municipality_code AND role.effective_from = current.starts_on
        JOIN ingestion.organization_observation AS commune ON (commune.batch_id, commune.source_entity_id) =
            (previous.id, role.organization_key) AND commune.display_name = current.municipality_name
        JOIN ingestion.declaration_observation AS before ON (before.batch_id, before.person_key) = (previous.id, role.person_key)
        JOIN ingestion.declaration_observation AS after ON (after.batch_id, after.person_key) = (current.batch_id, role.person_key)
            AND (before.provider_id, before.provider_version, before.filed_value, before.filed_precision)
                IS NOT DISTINCT FROM (after.provider_id, after.provider_version, after.filed_value, after.filed_precision)
        WHERE checked.position_observation_id = prior.id
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = origin.id)
          AND NOT EXISTS (SELECT FROM ingestion.hatvp_municipal_check WHERE position_observation_id = current.position_observation_id)
          AND NOT EXISTS (
              SELECT FROM ingestion.withdrawal WHERE source IN ('hatvp-municipal-registry', 'hatvp', 'entreprises')
                AND scope = 'observation' AND external_id = current.position_key
          )
          AND (CASE WHEN checked.siren IS NULL THEN 0 ELSE 3 END) = (
              SELECT count(*) FROM ingestion.hatvp_municipal_reference AS reference
              JOIN ingestion.document AS proof ON proof.id = reference.document_id
              WHERE reference.position_observation_id = prior.id
                AND NOT ingestion.hatvp_municipal_document_is_withdrawn(proof.external_id, proof.version, proof.url)
          )
          AND (checked.siren IS NULL OR (
              NOT ingestion.hatvp_municipal_siren_is_withdrawn(checked.siren)
              AND EXISTS (
                  SELECT FROM ingestion.hatvp_municipal_code_check AS code
                  WHERE (code.municipality_code, code.siren, code.name_key) =
                      (current.municipality_code, checked.siren, checked.name_key)
              )
              AND NOT EXISTS (
                  SELECT FROM ingestion.source_scope AS accepted
                  JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                      (accepted.source, accepted.scope, accepted.revision)
                  JOIN ingestion.legal_unit_observation AS unit ON unit.batch_id = batch.id
                  WHERE (accepted.source, accepted.scope) = ('entreprises', checked.siren)
                    AND ((unit.outcome = 'checked' AND unit.legal_form = '7210' AND unit.administrative_state = 'A'
                          AND unit.created_on <= current.starts_on) IS NOT TRUE
                         OR NOT EXISTS (SELECT FROM ingestion.public_observation WHERE batch_id = batch.id))
              )
          ));

        -- Only the checks left behind could have lost a sponsor.
        SELECT array_agg(DISTINCT checked.siren) INTO affected
        FROM ingestion.batch AS batch
        JOIN ingestion.observation AS role ON role.batch_id = batch.id
        JOIN ingestion.hatvp_municipal_check AS checked ON checked.position_observation_id = role.id
        WHERE (batch.source, batch.revision) = ('hatvp', OLD.revision) AND checked.siren IS NOT NULL;
    ELSE
        SELECT array_agg(DISTINCT siren) INTO affected FROM ingestion.hatvp_municipal_check WHERE siren IS NOT NULL;
    END IF;
    PERFORM knowledge.retire_municipal_requests(affected);
    RETURN NULL;
END;
$$;
