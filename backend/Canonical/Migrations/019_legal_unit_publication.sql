CREATE OR REPLACE VIEW read_model.public_contract_evidence AS
SELECT evidence.*
FROM ingestion.active_public_contract_evidence AS evidence
WHERE NOT evidence.buyer_identifier_valid OR NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = left(evidence.buyer_siret, 9) AND legal.outcome IN ('restricted', 'outside-scope')
);

CREATE OR REPLACE VIEW read_model.public_contract_modification AS
SELECT modification.*
FROM ingestion.active_public_contract_modification AS modification
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.public_contract_evidence WHERE observation_id = modification.observation_id LIMIT 1
) AS visible;

CREATE OR REPLACE VIEW read_model.public_contract_party AS
SELECT party.*
FROM ingestion.public_contract_party AS party
CROSS JOIN LATERAL (
    SELECT 1 FROM read_model.public_contract_evidence WHERE observation_id = party.observation_id LIMIT 1
) AS visible
WHERE (party.modification_key IS NULL OR EXISTS (
    SELECT FROM read_model.public_contract_modification
    WHERE observation_id = party.observation_id AND modification_key = party.modification_key
)) AND NOT EXISTS (
    SELECT FROM read_model.legal_unit_status AS legal
    WHERE legal.siren = party.siren AND legal.outcome IN ('restricted', 'outside-scope')
);

CREATE OR REPLACE VIEW read_model.identity AS
SELECT entity_id, kind, display_name, normalized_name, observation_id, source, source_entity_id, revision, document_id
FROM read_model.projected_identity AS projected
WHERE NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'document' AND withdrawal.external_id = projected.document_key
) AND NOT EXISTS (
    SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = projected.source
      AND withdrawal.scope = 'observation'
      AND withdrawal.external_id IN (projected.external_id, projected.source_record_id)
) AND NOT EXISTS (
    SELECT FROM read_model.projected_nominal_decision AS decision
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
        AND withdrawal.scope = 'document' AND withdrawal.external_id IN (decision.text_id, decision.article_id)
    WHERE decision.source = projected.source AND decision.source_record_id = projected.source_record_id
) AND NOT EXISTS (
    SELECT FROM ingestion.observation_withdrawal_key AS alias
    JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = projected.source
        AND withdrawal.scope = alias.scope AND withdrawal.external_id = alias.external_id
    WHERE alias.observation_id = projected.observation_id
) AND (
    projected.source <> 'hatvp' OR projected.kind <> 'organization' OR EXISTS (
        SELECT FROM read_model.projected_position AS role
        JOIN ingestion.public_observation AS evidence ON evidence.id = role.observation_id
        WHERE role.organization_id = projected.entity_id AND role.source = projected.source
          AND role.document_id = projected.document_id AND role.source_record_id = projected.source_record_id
    )
) AND (
    projected.source <> 'entreprises' OR EXISTS (
        SELECT FROM read_model.legal_unit AS legal
        WHERE legal.observation_id = projected.observation_id AND legal.entity_id = projected.entity_id
    )
);
