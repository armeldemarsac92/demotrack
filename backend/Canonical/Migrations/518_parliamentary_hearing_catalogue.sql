-- A catalogue identifies a verified edition, even when its text cannot be transferred.
-- An unreadable or incomplete collection never replaces the latest verified file.
CREATE TABLE ingestion.hearing_report_capture (
    source text NOT NULL REFERENCES ingestion.source(key),
    report_key text NOT NULL,
    document_id bigint NOT NULL,
    deposited_on date,
    cover_url text NOT NULL,
    discovery text NOT NULL CHECK (discovery IN ('manual_import', 'scheduled_collection', 'documentary_search')),
    seen_at timestamptz NOT NULL,
    PRIMARY KEY (source, report_key),
    FOREIGN KEY (source, document_id) REFERENCES ingestion.document(source, id)
);

CREATE TABLE ingestion.hearing_collection_window (
    source text NOT NULL REFERENCES ingestion.source(key),
    archive boolean NOT NULL,
    automatic boolean NOT NULL DEFAULT false,
    window_start date NOT NULL,
    window_end date NOT NULL CHECK (window_end >= window_start AND window_end - window_start < 31),
    complete boolean NOT NULL,
    split boolean NOT NULL DEFAULT false,
    retry_after timestamptz,
    checked_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    PRIMARY KEY (source, archive, window_start, window_end)
);

-- Search only the public holder of a corroborated, ended cabinet mandate.
-- The opinion may provide a lead but its private fields are never sent to an index.
CREATE VIEW knowledge.pending_parliamentary_affiliation AS
SELECT DISTINCT concat(office.observation_id, ':', plan.observation_id) AS request_key,
       plan.observation_id AS revision, applicant.given_name, applicant.family_name,
       greatest(office.effective_to, opinion.observed_on) AS after_on
FROM read_model.mandate_identity link
JOIN knowledge.mandate_input mandate ON mandate.observation_id = link.claim_observation_id
JOIN ingestion.position_observation office ON office.observation_id = link.decision_observation_id
JOIN read_model.projected_identity holder ON holder.entity_id = link.subject_id
JOIN ingestion.person_observation applicant ON applicant.observation_id = holder.observation_id
JOIN ingestion.public_observation actor ON actor.id = applicant.observation_id
JOIN ingestion.public_observation decision ON decision.id = office.observation_id
JOIN ingestion.public_observation appointment ON appointment.id = mandate.observation_id
JOIN ingestion.position_observation plan ON (plan.batch_id, plan.person_key) = (office.batch_id, office.person_key)
JOIN ingestion.organization_observation firm ON (firm.batch_id, firm.source_entity_id) = (plan.batch_id, plan.organization_key)
JOIN ingestion.observation opinion ON opinion.id = plan.observation_id
WHERE mandate.basis = 'Appointment' AND office.position_kind = 'ministerial_cabinet' AND office.temporal_status = 'ended'
  AND office.effective_to IS NOT NULL AND office.effective_to <= opinion.observed_on
  AND opinion.assertion_kind IN ('official_record', 'assertion')
  AND plan.position_kind = 'professional_affiliation' AND plan.temporal_status = 'planned'
  AND plan.effective_from IS NULL AND plan.effective_to IS NULL AND NOT plan.temporal_conflict
  AND btrim(applicant.given_name) <> '' AND btrim(applicant.family_name) <> ''
  AND btrim(plan.normalized_title) <> '' AND btrim(firm.normalized_name) <> ''
  AND knowledge.career_lead_current(plan.observation_id) AND knowledge.career_lead_current(firm.observation_id)
  AND NOT EXISTS (SELECT FROM knowledge.current_career_support career WHERE career.former = office.observation_id AND career.plan = plan.observation_id);

-- A later verified edition invalidates pending use of an earlier capture. The
-- existing document supports retain their historical proof until an explicit
-- withdrawal or independent replacement retires them.
CREATE OR REPLACE VIEW ingestion.available_document_reading AS
SELECT d.* FROM ingestion.document_reading_key d
WHERE jsonb_typeof(d.analysis_input -> 'Groups') = 'array'
  AND jsonb_typeof(d.analysis_input -> 'Aliases') = 'array'
  AND NOT EXISTS (SELECT FROM ingestion.document_reading_restriction WHERE id = d.id)
  AND NOT EXISTS (SELECT FROM ingestion.legacy_reading_restriction WHERE id = d.id)
  AND (NOT d.analysis_input ? 'HearingCatalogueDocumentId' OR EXISTS (
      SELECT FROM ingestion.hearing_report_capture c
      WHERE c.source = d.source AND c.document_id = (d.analysis_input->>'HearingCatalogueDocumentId')::bigint
      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = c.document_id)
      AND NOT EXISTS (
          SELECT FROM ingestion.document original JOIN ingestion.document newer
            ON (newer.source, newer.external_id, newer.version) = (original.source, original.external_id, original.version)
          WHERE original.id = d.id AND (newer.collected_at, newer.id) > (original.collected_at, original.id))));

-- The date of the independently reviewed hearing is distinct from any period
-- of employment. If the date is missing, the evidence is still an affiliation.
DO $$
BEGIN
    EXECUTE format($view$
        CREATE OR REPLACE VIEW read_model.hearing AS
        %s
        UNION ALL
        SELECT p.observation_id, (support.approved->>'HearingOn')::date
        FROM ingestion.position_observation p
        JOIN ingestion.observation o ON o.id = p.observation_id
        JOIN knowledge.document_support support ON support.external_id = o.external_id AND support.withdrawn_at IS NULL
        JOIN ingestion.observation_document linked ON linked.observation_id = p.observation_id AND linked.document_id = support.document_id
        JOIN ingestion.document d ON d.id = linked.document_id
        WHERE d.source = support.source AND d.analysis_input ? 'HearingAnnex'
          AND p.position_kind IN ('professional_affiliation', 'institutional_relations')
    $view$, rtrim(pg_get_viewdef('read_model.hearing'::regclass), E'; \n'));
END
$$;
