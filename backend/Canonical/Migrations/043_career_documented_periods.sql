CREATE OR REPLACE FUNCTION read_model.refresh_career_facts(source text) RETURNS void
LANGUAGE plpgsql AS $$
BEGIN
    PERFORM FROM ingestion.source WHERE key = $1 FOR NO KEY UPDATE;
    DELETE FROM read_model.career_fact AS fact WHERE fact.source = $1;

    INSERT INTO read_model.career_fact (
        observation_id, person_id, organization_id, institution_key, position_key, source, revision, position_kind,
        normalized_title, assertion_kind, documented_sector, institutional, cabinet, collaboration, lobbying,
        bodacc_candidate, earliest_start, latest_end, window_start, window_end
    )
    SELECT position.observation_id, position.person_id, position.organization_id,
           CASE WHEN position.source IN ('assemblee', 'assemblee-archives') THEN detail.organization_key
                ELSE position.organization_id::text END,
           position.external_id, position.source, position.revision, detail.position_kind, detail.normalized_title, proof.assertion_kind,
           CASE WHEN classification.institutional OR classification.collaboration
                     OR (position.source = 'hatvp' AND detail.position_kind = 'elected_mandate') THEN 'public'
                ELSE coalesce(organization.sector, 'unknown') END,
           classification.institutional,
           classification.institutional AND (
               detail.position_kind = 'ministerial_cabinet'
               OR lower(coalesce(organization.original_type, '')) IN ('cabinet ministériel', 'cabinet ministeriel')
               OR organization.normalized_name ~ '^cabinet (du premier ministre|du ministre |de la ministre |du secretaire d etat|de la secretaire d etat)'
           ),
           classification.collaboration,
           position.source = 'lobbying' AND detail.position_kind = 'lobbying_representative'
               AND proof.assertion_kind = 'declaration',
           position.source = 'hatvp' AND detail.position_kind = 'management'
               AND proof.locator LIKE '%/participationDirigeantDto/items[%'
               AND detail.declared_retained IS DISTINCT FROM false,
           bounds.earliest_start, bounds.latest_end,
           coalesce(bounds.earliest_start::date, detail.effective_to,
               CASE WHEN detail.temporal_status = 'observed_current' THEN proof.observed_on END),
           coalesce(bounds.latest_end::date,
               CASE WHEN detail.temporal_status = 'observed_current'
                         AND (bounds.earliest_start IS NULL OR proof.observed_on >= bounds.earliest_start::date)
                    THEN proof.observed_on END,
               bounds.latest_start::date)
    FROM read_model.projected_position AS position
    JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (position.source, position.revision)
    JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
    JOIN ingestion.observation AS proof ON proof.id = position.observation_id AND proof.visibility = 'public'
    LEFT JOIN ingestion.organization_observation AS organization
        ON (organization.batch_id, organization.source_entity_id) = (detail.batch_id, detail.organization_key)
    CROSS JOIN LATERAL (
        SELECT proof.assertion_kind = 'official_record' AND position.organization_id IS NOT NULL
                   AND organization.sector IS NOT DISTINCT FROM 'public'
                   AND ((position.source = 'dila' AND detail.position_kind IN ('administrative_assignment', 'ministerial_cabinet')
                         AND organization.organization_kind = 'administrative_service')
                        OR (position.source IN ('assemblee', 'assemblee-archives', 'senat')
                            AND detail.position_kind = 'parliamentary_mandate')) AS institutional,
               position.source = 'assemblee' AND detail.position_kind = 'parliamentary_collaboration'
                   AND proof.assertion_kind = 'official_record' AS collaboration
    ) AS classification
    CROSS JOIN LATERAL (
        SELECT read_model.career_date_boundary(detail.effective_from, detail.effective_from_precision,
                   detail.effective_from_raw, false) AS earliest_start,
               read_model.career_date_boundary(detail.effective_from, detail.effective_from_precision,
                   detail.effective_from_raw, true) AS latest_start,
               read_model.career_date_boundary(detail.effective_to, detail.effective_to_precision,
                   detail.effective_to_raw, true) AS latest_end
    ) AS bounds
    WHERE position.source = $1 AND NOT detail.temporal_conflict AND detail.temporal_status <> 'planned'
      AND (bounds.earliest_start IS NULL OR bounds.latest_end IS NULL OR bounds.earliest_start <= bounds.latest_end);
END;
$$;

-- An observation date anchors the period only when the source explicitly observed the role as current.
UPDATE read_model.career_fact AS fact
SET window_start = NULL, window_end = NULL
FROM ingestion.position_observation AS detail
WHERE detail.observation_id = fact.observation_id AND fact.earliest_start IS NULL AND fact.latest_end IS NULL
  AND detail.temporal_status <> 'observed_current' AND fact.window_start IS NOT NULL;
