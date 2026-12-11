CREATE TABLE knowledge.dated_appointment_claim (
    observation_id bigint PRIMARY KEY REFERENCES knowledge.position (observation_id),
    claimant_id uuid NOT NULL REFERENCES knowledge.identity (id),
    normalized_name text NOT NULL CHECK (btrim(normalized_name) <> ''),
    source text NOT NULL REFERENCES ingestion.source (key),
    starts_on date NOT NULL,
    pending boolean NOT NULL DEFAULT true
);

CREATE INDEX dated_appointment_claim_name_idx ON knowledge.dated_appointment_claim (normalized_name, starts_on);
CREATE INDEX dated_appointment_claim_claimant_idx ON knowledge.dated_appointment_claim (claimant_id);
CREATE INDEX dated_appointment_claim_source_idx ON knowledge.dated_appointment_claim (source);
CREATE INDEX dated_appointment_claim_pending_idx ON knowledge.dated_appointment_claim (normalized_name) WHERE pending;

ALTER TABLE ingestion.nominal_decision_observation
    ADD COLUMN government_act_article_ids text[] NOT NULL DEFAULT '{}',
    ADD CHECK (cardinality(government_act_article_ids) = 0 OR (
        government_act_silent AND article_id = ANY(government_act_article_ids)
    ));

CREATE VIEW read_model.dated_appointment_signature AS
SELECT decision.observation_id, decision.signed_on
FROM read_model.government_nominal_decision_proof AS decision
JOIN ingestion.nominal_decision_observation AS detail ON detail.observation_id = decision.observation_id
WHERE decision.government_act_silent AND cardinality(detail.government_act_article_ids) > 0
  AND NOT EXISTS (
      SELECT FROM unnest(detail.government_act_article_ids) AS article(id)
      JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = decision.source
          AND withdrawal.scope = 'document' AND withdrawal.external_id = article.id
  );

CREATE VIEW knowledge.dated_appointment_claim_input AS
SELECT assignment.observation_id, assignment.person_id AS claimant_id, claimant.normalized_name,
       assignment.source, detail.effective_from AS starts_on
FROM read_model.projected_position AS assignment
JOIN ingestion.position_observation AS detail ON detail.observation_id = assignment.observation_id
JOIN ingestion.observation AS proof ON proof.id = assignment.observation_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = assignment.person_id AND claimant.kind = 'person'
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
    AND organization.kind = 'organization'
WHERE detail.position_kind IN ('administrative_assignment', 'ministerial_cabinet')
  AND detail.temporal_status = 'ended' AND NOT detail.temporal_conflict
  AND detail.effective_from_precision = 'day' AND detail.effective_to_precision = 'day'
  AND detail.effective_from < detail.effective_to AND detail.effective_to <= proof.observed_on
  AND proof.visibility = 'public' AND proof.assertion_kind = 'official_record'
  AND btrim(claimant.normalized_name) <> '';

INSERT INTO knowledge.dated_appointment_claim (observation_id, claimant_id, normalized_name, source, starts_on)
SELECT observation_id, claimant_id, normalized_name, source, starts_on
FROM knowledge.dated_appointment_claim_input;

ALTER TABLE knowledge.identity_resolution_transition
    ADD COLUMN evidence_basis text,
    ADD CONSTRAINT identity_resolution_transition_evidence_basis_check CHECK (
        evidence_basis IS NULL OR (
            method = 'nominal_document' AND evidence_basis IN ('document_reference', 'independent_appointment')
        )
    );

UPDATE knowledge.identity_resolution_transition
SET evidence_basis = 'document_reference'
WHERE method = 'nominal_document';

CREATE OR REPLACE VIEW read_model.nominal_identity_link_evidence AS
SELECT candidate.claimant_id AS canonical_id, candidate.subject_id AS alias_id, candidate.claim_observation_id,
       candidate.decision_observation_id, NULLIF(candidate.reference_id, '') AS reference_id, candidate.rule_version
FROM knowledge.identity_candidate AS candidate
JOIN read_model.projected_position AS assignment ON assignment.observation_id = candidate.claim_observation_id
    AND assignment.person_id = candidate.claimant_id
JOIN read_model.projected_identity AS claimant ON claimant.entity_id = candidate.claimant_id
JOIN read_model.projected_identity AS organization ON organization.entity_id = assignment.organization_id
WHERE candidate.method = 'nominal_document' AND candidate.state = 'confirmed' AND candidate.rule_version = 2 AND EXISTS (
    SELECT FROM read_model.nominal_decision AS decision
    WHERE decision.observation_id = candidate.decision_observation_id AND decision.subject_id = candidate.subject_id
      AND (candidate.reference_id <> '' OR (
          decision.decision_kind = 'nomination'
          AND EXISTS (SELECT FROM ingestion.public_observation AS proof WHERE proof.id = decision.observation_id)
          AND EXISTS (
              SELECT FROM knowledge.dated_appointment_claim AS claim
              WHERE claim.observation_id = assignment.observation_id AND claim.claimant_id = claimant.entity_id
                AND claim.source = assignment.source AND claim.source <> decision.source
                AND claim.normalized_name = claimant.normalized_name AND claim.normalized_name = decision.normalized_name
                AND (decision.effective_on = claim.starts_on OR (
                    decision.effective_on IS NULL AND decision.signed_on = claim.starts_on
                    AND EXISTS (
                        SELECT FROM read_model.dated_appointment_signature AS signature
                        WHERE signature.observation_id = decision.observation_id
                    )
                ))
          )
      ))
) AND EXISTS (
    SELECT FROM ingestion.public_observation AS proof WHERE proof.id = assignment.observation_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = claimant.entity_id
) AND EXISTS (
    SELECT FROM read_model.identity_document_proof AS proof WHERE proof.entity_id = organization.entity_id
);

-- The former graph keyed these documents by edition. Keep the keys bound to the exact
-- bytes (and, where applicable, the resource or mapping) rather than the canonical filename.
CREATE OR REPLACE FUNCTION ingestion.document_withdrawal_keys(document_source text, document_key text, document_version text, digest text)
RETURNS text[] LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT ARRAY[document_key] || CASE document_source
        WHEN 'hatvp' THEN ARRAY['hatvp:' || digest || ':v2', 'hatvp:' || digest || ':v6',
                                'hatvp:' || digest || ':v7', 'hatvp:' || digest || ':v9']
        WHEN 'lobbying' THEN ARRAY['lobbying:' || digest]
        WHEN 'assemblee' THEN ARRAY['assemblee:' || digest,
                                   'assemblee:' || digest || ':mandates-v3',
                                   'assemblee:' || digest || ':mandates-v4',
                                   'assemblee:' || digest || ':mandates-v5']
        WHEN 'assemblee-archives' THEN ARRAY['assemblee-archives:' || digest || ':mandates-v1']
        WHEN 'senat' THEN ARRAY['senat:' || digest || ':mandates-v2']
        WHEN 'dila' THEN ARRAY['dila:' || digest || ':v2']
        WHEN 'assemblee-votes' THEN ARRAY['assemblee:' || digest]
        WHEN 'senat-votes' THEN ARRAY['senat:' || digest]
        WHEN 'assemblee-amendments' THEN ARRAY['assemblee-amendments:' || digest]
        WHEN 'senat-amendments' THEN ARRAY['senat-amendments:' || digest]
        WHEN 'decp' THEN ARRAY['decp:' || substring(document_version FROM
            '^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}):') || ':' || digest]
        WHEN 'entreprises' THEN ARRAY['entreprises:' || substring(document_key FROM
            '^annuaire:siren:([0-9]{9})$') || ':' || digest]
        WHEN 'recusals' THEN ARRAY['recusals:registre:' || digest]
        WHEN 'jorf' THEN ARRAY(SELECT 'jorf:' || digest || ':rules:' || version
                               FROM generate_series(7, 12) AS mapping(version) ORDER BY version)
        ELSE ARRAY[]::text[]
    END;
$$;

-- A historical "year" withdrawal targets articles from the same stock bytes in its stated years.
CREATE OR REPLACE FUNCTION ingestion.jorf_stock_withdrawal_applies(key text, stock_version text, digest text, published_on date)
RETURNS boolean LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
    SELECT split_part(stock_version, ':', 3) = 'stock' AND EXISTS (
        SELECT FROM regexp_match(key, '^jorf:([0-9a-f]{64}):year:([0-9]{4})(?:-([0-9]{4}))?:rules:(?:[1-9]|1[0-2])$') AS match(parts)
        WHERE match.parts[1] = digest
          AND extract(year FROM published_on) BETWEEN match.parts[2]::integer
                                                  AND coalesce(match.parts[3], match.parts[2])::integer
    );
$$;
