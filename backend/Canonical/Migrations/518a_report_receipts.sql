-- A restored publication can have a public identity proof without a
-- general release of the report. Record the precise authorized association
-- before changing the proof reader. Never infer a hearing date from it.
CREATE TABLE knowledge.hearing_affiliation_receipt (
    mention_id bigint PRIMARY KEY REFERENCES ingestion.observation(id),
    reference_id bigint NOT NULL REFERENCES ingestion.observation(id),
    holder_id bigint NOT NULL REFERENCES ingestion.observation(id),
    employer_id bigint NOT NULL REFERENCES ingestion.observation(id),
    binding_id uuid NOT NULL REFERENCES knowledge.document_analysis_binding(binding_id)
);
CREATE INDEX hearing_receipt_holder ON knowledge.hearing_affiliation_receipt(holder_id);
CREATE INDEX hearing_receipt_employer ON knowledge.hearing_affiliation_receipt(employer_id);

CREATE VIEW knowledge.current_hearing_affiliation_receipt AS
SELECT mention_id FROM knowledge.hearing_affiliation_receipt WHERE false;

DO $$
BEGIN
    IF to_regclass('read_model.official_position_affiliation_link_evidence') IS NULL THEN RETURN; END IF;

    -- Removing one observation redacts the entire shared analysis. Its other
    -- already published proofs remain usable only for that precise cause.
    -- A document withdrawal or a different revocation still closes the scope.
    CREATE VIEW knowledge.archived_hearing_reading AS
    SELECT proof.* FROM knowledge.document_analysis_binding proof
    WHERE (proof.withdrawn_at IS NULL OR EXISTS (
        SELECT FROM ingestion.withdrawal w
        JOIN ingestion.observation removed ON removed.batch_id = proof.admitted_batch_id
            AND removed.external_id = w.external_id
        JOIN knowledge.document_analysis_attempt attempt ON attempt.id = proof.attempt_id
        WHERE (w.source, w.scope, w.changed_in) = (proof.kind, 'observation', proof.changed_in)
          AND starts_with(w.external_id, proof.request_key || ':')
          AND attempt.payload_redacted_at IS NOT NULL AND attempt.response_json IS NULL
    ))
    AND NOT EXISTS (
        SELECT FROM ingestion.withdrawal w WHERE w.source = proof.kind
          AND ((w.scope = 'document' AND (w.external_id = proof.request_key OR w.external_id = ANY(proof.document_aliases)))
               OR (w.scope = 'observation' AND w.external_id = proof.request_key))
    );

    CREATE OR REPLACE VIEW knowledge.current_hearing_affiliation_receipt AS
    SELECT receipt.mention_id FROM knowledge.hearing_affiliation_receipt receipt
    JOIN knowledge.archived_hearing_reading proof ON proof.binding_id = receipt.binding_id
    JOIN knowledge.batch_publication accepted ON accepted.batch_id = proof.admitted_batch_id
    JOIN ingestion.batch b ON b.id = accepted.batch_id
    JOIN ingestion.source_scope current ON (current.source, current.scope, current.revision) =
        (b.source, b.publication_scope, b.revision)
    JOIN knowledge.scope_projection projected ON (projected.source, projected.scope, projected.revision) =
        (current.source, current.scope, current.revision)
    WHERE NOT EXISTS (
        SELECT FROM unnest(ARRAY[receipt.mention_id, receipt.holder_id, receipt.employer_id]) piece(id)
        WHERE NOT EXISTS (SELECT FROM ingestion.public_observation o
                          WHERE o.id = piece.id AND o.batch_id = b.id OFFSET 0)
    );

    -- The V adapter used the publication day to compare two observations.
    -- Bind only the attested role and its two participants to that exact
    -- edition, receipt and reference. No new decision can acquire this grant.
    INSERT INTO knowledge.hearing_affiliation_receipt
    SELECT link.decision_observation_id, link.claim_observation_id, actor.observation_id, institution.observation_id, proof.binding_id
    FROM read_model.official_position_affiliation_link_evidence link
    JOIN ingestion.position_observation role ON role.observation_id = link.decision_observation_id
    JOIN ingestion.batch b ON b.id = role.batch_id
    JOIN ingestion.person_observation actor ON (actor.batch_id, actor.source_entity_id) = (b.id, role.person_key)
    JOIN ingestion.organization_observation institution ON (institution.batch_id, institution.source_entity_id) = (b.id, role.organization_key)
    JOIN knowledge.archived_hearing_reading proof ON proof.admitted_batch_id = b.id
    JOIN knowledge.document_analysis_attempt attempt ON attempt.id = proof.attempt_id
    JOIN ingestion.document input ON (input.source, input.id) = (b.source, proof.input_document_id)
    JOIN ingestion.document capture ON (capture.source, capture.id) = (b.source, b.document_id)
    JOIN ingestion.observation_document linked ON linked.observation_id = role.observation_id
    JOIN ingestion.document report ON (report.source, report.id) = (b.source, linked.document_id)
    WHERE b.source = 'assemblee-hearings' AND b.publication_scope <> '' AND NOT b.native_publication
      AND role.affiliation_identity_role = 'mention' AND role.affiliation_hearing_on IS NULL
      AND role.temporal_status = 'unknown' AND role.effective_from IS NULL AND role.effective_to IS NULL
      AND proof.admitted_at IS NOT NULL
      AND (proof.kind, proof.request_key, proof.input_revision) = (b.source, b.publication_scope, input.id)
      AND attempt.contract_version = 'assembly-hearing-responses-v1' AND attempt.status = 'response_received'
      AND starts_with(proof.document_version, attempt.contract_version || ':')
      AND (report.external_id, report.version, report.sha256) = (b.publication_scope, proof.document_version, proof.document_sha256)
      AND (input.external_id, input.version, input.sha256, input.url, input.license, input.producer) =
          (report.external_id, 'analysis-input:' || report.version, report.sha256, report.url, report.license, report.producer)
      AND (capture.external_id, capture.version, capture.sha256, capture.url, capture.published_on, capture.license, capture.producer) =
          (report.external_id, report.version || ':capture:' || b.revision, report.sha256, report.url, report.published_on, report.license, report.producer)
      AND report.url LIKE 'https://www.assemblee-nationale.fr/%' AND report.title <> '' AND report.license <> ''
      AND proof.document_aliases @> ARRAY[report.url]
      AND read_model.territorial_link_allowed(link.canonical_id, link.alias_id)
      AND NOT EXISTS (
          SELECT FROM unnest(ARRAY[role.observation_id, actor.observation_id, institution.observation_id]) member(id)
          WHERE NOT EXISTS (
              SELECT FROM ingestion.public_observation o
              JOIN ingestion.observation_document doc ON doc.observation_id = o.id AND doc.document_id = report.id
              JOIN ingestion.observation_withdrawal_key w ON (w.observation_id, w.scope, w.external_id) = (o.id, 'document', report.url)
              WHERE (o.id, o.batch_id, o.source_record_id, o.observed_on) = (member.id, b.id, report.external_id, report.published_on)
                AND o.assertion_kind = 'official_record' AND o.locator <> ''
          )
      );
END;
$$;

-- An undated mention must still be presented as a hearing, including in
-- the graph. The original observation date remains the date of the report.
DO $$
BEGIN
    EXECUTE format('CREATE OR REPLACE VIEW read_model.hearing AS %s
        UNION ALL SELECT mention_id, NULL::date FROM knowledge.hearing_affiliation_receipt',
        rtrim(pg_get_viewdef('read_model.hearing'::regclass), E'; \n'));
END;
$$;
