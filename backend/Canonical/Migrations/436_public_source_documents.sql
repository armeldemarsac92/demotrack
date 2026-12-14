CREATE INDEX IF NOT EXISTS observation_document_by_document_idx
    ON ingestion.observation_document (document_id, observation_id);
CREATE INDEX source_document_identity_idx ON read_model.projected_identity (document_id, observation_id);
CREATE INDEX source_document_position_idx ON read_model.projected_position (document_id, observation_id);
CREATE INDEX source_document_relationship_idx ON read_model.projected_relationship (document_id, observation_id);

CREATE VIEW read_model.source_document_projected_proof AS
SELECT document_id, observation_id FROM read_model.projected_identity
UNION ALL SELECT document_id, observation_id FROM read_model.projected_position
UNION ALL SELECT document_id, observation_id FROM read_model.projected_relationship;

-- Historical connector document keys, reconstructed only from retained provenance.
CREATE FUNCTION ingestion.legacy_public_document_key(source text, external_id text, version text, sha256 text) RETURNS text
LANGUAGE sql IMMUTABLE STRICT AS $key$
    SELECT CASE source
        WHEN 'assemblee' THEN 'assemblee:' || sha256 || ':mandates-v5'
        WHEN 'assemblee-archives' THEN 'assemblee-archives:' || sha256 || ':mandates-v1'
        WHEN 'assemblee-votes' THEN 'assemblee:' || sha256
        WHEN 'senat' THEN 'senat:' || sha256 || ':mandates-v2'
        WHEN 'senat-votes' THEN 'senat:' || sha256
        WHEN 'assemblee-amendments' THEN 'assemblee-amendments:' || sha256
        WHEN 'senat-amendments' THEN 'senat-amendments:' || sha256
        WHEN 'dila' THEN 'dila:' || sha256 || ':v2'
        WHEN 'hatvp' THEN 'hatvp:' || sha256 || ':v9'
        WHEN 'lobbying' THEN 'lobbying:' || sha256
        WHEN 'senat-agas' THEN 'senat-agas:v2:' || sha256
        WHEN 'entreprises' THEN 'entreprises:' || substring(external_id FROM '^annuaire:siren:([0-9]{9})$')
            || ':' || sha256
        WHEN 'decp' THEN 'decp:' || substring(version FROM
            '^([0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}):') || ':' || sha256
        WHEN 'ethics' THEN CASE WHEN external_id = 'table-deliberations' THEN 'ethics:catalogue:' || sha256 END
        WHEN 'recusals' THEN 'recusals:registre:' || sha256
        WHEN 'recusals-stock' THEN 'recusals-stock:' || encode(pg_catalog.sha256(convert_to(
            '1' || chr(10) || split_part(version, ':', 1) || chr(10) || 'recusals:'
            || substring(external_id FROM '^(JORFARTI[0-9]{12})$') || ':' || sha256, 'UTF8')), 'hex')
        WHEN 'jorf' THEN 'jorf:' || sha256
            || coalesce(':year:' || substring(version from ':stock:([0-9]{4}(?:-[0-9]{4})?)(?:$|:)'), '')
            || ':rules:8'
        -- BiographyImport hashed the mapped profile. Its payload digest alone cannot identify the old page.
        ELSE CASE WHEN source IN ('biographies', 'ecologie-biographies', 'bercy-biographies')
            AND external_id ~ ('^' || source || ':[0-9a-f]{64}$') THEN external_id END
    END;
$key$;

CREATE INDEX source_document_legacy_key_idx ON ingestion.document
    (ingestion.legacy_public_document_key(source, external_id, version, sha256) COLLATE "C", collected_at DESC, id DESC);

-- Share withdrawals with profiles, positions and the graph on both schemas.
CREATE OR REPLACE VIEW ingestion.withdrawn_document AS
SELECT document.id, document.source, withdrawal.external_id AS withdrawal_key
FROM ingestion.document AS document
JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = document.source AND withdrawal.scope = 'document'
  AND withdrawal.external_id = ANY (
      ingestion.document_withdrawal_keys(document.source, document.external_id, document.version, document.sha256)
      || ARRAY[nullif(document.url, ''),
               ingestion.legacy_public_document_key(document.source, document.external_id, document.version, document.sha256)]
  );

-- A published snapshot can retain proofs projected from older revisions.
-- Reuse each projection's visibility checks, including the state of participants.
DO $migration$
BEGIN
    IF to_regclass('read_model.nominal_decision') IS NULL THEN
        CREATE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $proof$ SELECT false $proof$;

        CREATE FUNCTION read_model.source_document_scoped_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE sql STABLE STRICT AS $scope$ SELECT false $scope$;
    ELSE
        CREATE INDEX source_document_nominal_decision_idx ON read_model.projected_nominal_decision (document_id, observation_id);
        CREATE OR REPLACE VIEW read_model.source_document_projected_proof AS
        SELECT document_id, observation_id FROM read_model.projected_identity
        UNION ALL SELECT document_id, observation_id FROM read_model.projected_position
        UNION ALL SELECT document_id, observation_id FROM read_model.projected_relationship
        UNION ALL SELECT document_id, observation_id FROM read_model.projected_nominal_decision;

        CREATE FUNCTION read_model.source_document_typed_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $proof$
        BEGIN
            RETURN CASE kind
                WHEN 'nominal_decision' THEN EXISTS (SELECT FROM read_model.nominal_decision WHERE observation_id = proof_id)
                WHEN 'interest' THEN EXISTS (SELECT FROM read_model.interest WHERE observation_id = proof_id)
                WHEN 'declaration' THEN EXISTS (SELECT FROM read_model.declaration WHERE observation_id = proof_id)
                WHEN 'ballot' THEN EXISTS (SELECT FROM read_model.parliament_ballot WHERE observation_id = proof_id)
                WHEN 'amendment' THEN EXISTS (SELECT FROM read_model.parliament_amendment WHERE observation_id = proof_id)
                WHEN 'public_contract' THEN EXISTS (SELECT FROM read_model.public_contract_evidence WHERE observation_id = proof_id)
                WHEN 'lobbying_exercise' THEN EXISTS (SELECT FROM read_model.lobbying_exercise WHERE observation_id = proof_id)
                WHEN 'lobbying_activity' THEN EXISTS (SELECT FROM read_model.lobbying_activity WHERE observation_id = proof_id)
                WHEN 'lobbying_client' THEN EXISTS (SELECT FROM read_model.lobbying_client WHERE observation_id = proof_id)
                WHEN 'ethics_opinion' THEN EXISTS (SELECT FROM read_model.prevention_proof WHERE id = proof_id)
                WHEN 'recusal' THEN EXISTS (SELECT FROM read_model.prevention_proof WHERE id = proof_id)
                ELSE false END;
        END
        $proof$;

        -- The legal register and the procurement read model publish their scopes independently.
        CREATE FUNCTION read_model.source_document_scoped_proof_is_public(proof_id bigint, kind text)
        RETURNS boolean LANGUAGE plpgsql STABLE STRICT SET jit = off SET plan_cache_mode = force_generic_plan AS $scope$
        BEGIN
            RETURN CASE kind
                WHEN 'amendment' THEN EXISTS (SELECT FROM read_model.parliament_amendment WHERE observation_id = proof_id)
                WHEN 'organization' THEN EXISTS (
                    SELECT FROM ingestion.organization_observation AS organization
                    JOIN LATERAL (
                        SELECT FROM read_model.legal_unit AS legal
                        WHERE legal.siren = substring(organization.source_entity_id FROM '^entreprises:siren:([0-9]{9})$')
                          AND legal.observation_id = proof_id LIMIT 1
                    ) AS legal ON true
                    WHERE organization.observation_id = proof_id AND organization.organization_kind = 'legal_unit'
                )
                WHEN 'public_contract' THEN EXISTS (SELECT FROM read_model.public_contract_evidence WHERE observation_id = proof_id)
                ELSE false END;
        END
        $scope$;
    END IF;
END
$migration$;
