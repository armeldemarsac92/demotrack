-- V registered a producer-specific reader for all exact identifiers. Use
-- the authority already validated on the typed person (442). Keep the
-- historical parliamentary views for their own employment and archive data.
DO $authority$
DECLARE
    view_sql text;
BEGIN
    IF to_regclass('knowledge.identity_publication_proof_adapter') IS NULL THEN
        RETURN;
    END IF;

    CREATE VIEW read_model.provider_person_proof AS
    SELECT actor.entity_id, actor.source, actor.source_entity_id, person.identifier_authority,
           actor.observation_id, actor.source_record_id
    FROM read_model.projected_identity actor
    JOIN knowledge.identity registered ON registered.id = actor.entity_id
        AND (registered.source, registered.kind, registered.source_entity_id) =
            (actor.source, actor.kind, actor.source_entity_id)
    JOIN ingestion.person_observation person ON person.observation_id = actor.observation_id
        AND person.source_entity_id = actor.source_entity_id
    JOIN ingestion.batch b ON b.id = person.batch_id AND b.publication_scope = ''
        AND (b.source, b.revision, b.document_id) = (actor.source, actor.revision, actor.document_id)
    WHERE actor.kind = 'person' AND person.identifier_authority <> '' AND actor.source_record_id <> ''
      AND actor.source_entity_id = person.identifier_authority || ':person:' || actor.source_record_id
      AND read_model.source_edition_is_current(b.source, b.revision)
      AND EXISTS (
          SELECT FROM ingestion.public_observation proof
          WHERE (proof.id, proof.batch_id, proof.kind, proof.external_id, proof.source_record_id) =
                (actor.observation_id, b.id, actor.kind, actor.external_id, actor.source_record_id)
            AND proof.assertion_kind = 'official_record' OFFSET 0);

    CREATE VIEW read_model.provider_identity_link_evidence AS
    SELECT d.claimant_id AS canonical_id, d.subject_id AS alias_id, NULL::bigint AS claim_observation_id,
           NULL::bigint AS decision_observation_id, NULL::text AS reference_id, d.rule_version, d.method,
           master.observation_id AS canonical_observation_id, peer.observation_id AS alias_observation_id,
           master.source_record_id AS provider_entity_id
    FROM knowledge.identity_candidate d
    JOIN knowledge.identity_publication_proof_adapter adapter ON adapter.method = d.method AND adapter.direct_rule_version = d.rule_version
    JOIN read_model.provider_person_proof master ON (master.entity_id, master.observation_id, master.source_entity_id) =
        (d.claimant_id, d.claim_observation_id, d.reference_id) AND master.source = master.identifier_authority
    JOIN read_model.provider_person_proof peer ON (peer.entity_id, peer.observation_id, peer.source_entity_id) =
        (d.subject_id, d.decision_observation_id, d.reference_id) AND peer.source <> master.source
        AND (peer.identifier_authority, peer.source_record_id) = (master.identifier_authority, master.source_record_id)
    WHERE d.method = 'exact_provider_id' AND d.state = 'confirmed';

    CREATE FUNCTION read_model.provider_identity_link_evidence_at(requested_canonical uuid, requested_alias uuid)
    RETURNS SETOF read_model.visible_identity_link LANGUAGE sql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $$
        SELECT * FROM read_model.provider_identity_link_evidence
        WHERE (canonical_id, alias_id) = (requested_canonical, requested_alias)
    $$;
    UPDATE knowledge.identity_publication_proof_adapter
    SET proof_view = 'read_model.provider_identity_link_evidence', neighbor_view = 'read_model.provider_identity_link_evidence',
        pair_lookup = 'read_model.provider_identity_link_evidence_at'
    WHERE method = 'exact_provider_id';

    view_sql := pg_get_viewdef('read_model.identity_link_evidence'::regclass);
    IF strpos(view_sql, 'read_model.assemblee_identity_link_evidence ') = 0 THEN
        RAISE EXCEPTION 'Missing legacy identifier projection';
    END IF;
    EXECUTE 'CREATE OR REPLACE VIEW read_model.identity_link_evidence AS ' ||
        replace(view_sql, 'read_model.assemblee_identity_link_evidence ', 'read_model.provider_identity_link_evidence ');
END;
$authority$;
