CREATE OR REPLACE FUNCTION knowledge.lobbying_recent_mobility_intent_is_current(
    former_position_id bigint, planned_position_id bigint, planned_organization_id bigint)
RETURNS boolean LANGUAGE sql STABLE STRICT AS $$
    SELECT EXISTS (
        SELECT
        FROM ingestion.position_observation AS former
        JOIN ingestion.public_observation AS claim ON (claim.id, claim.batch_id) = (former.observation_id, former.batch_id)
            AND claim.assertion_kind = 'official_record'
        JOIN ingestion.batch AS batch ON batch.id = former.batch_id
        JOIN ingestion.document AS notice ON notice.id = batch.document_id
        JOIN ingestion.position_observation AS planned ON (planned.observation_id, planned.batch_id, planned.person_key) =
            ($2, batch.id, former.person_key)
        JOIN ingestion.organization_observation AS company ON (company.observation_id, company.batch_id, company.source_entity_id) =
            ($3, batch.id, planned.organization_key)
        JOIN ingestion.observation AS proposal ON (proposal.id, proposal.observed_on) = (planned.observation_id, claim.observed_on)
            AND proposal.visibility = 'restricted' AND proposal.assertion_kind = 'assertion'
        JOIN ingestion.observation AS employer ON (employer.id, employer.observed_on) = (company.observation_id, claim.observed_on)
        WHERE former.observation_id = $1 AND former.position_kind = 'ministerial_cabinet'
          AND batch.source = 'hatvp-mobility-opinions' AND batch.publication_scope <> ''
          AND read_model.graph_scope_is_current(batch.source, batch.publication_scope, batch.revision)
          AND planned.temporal_status = 'planned'
          AND NOT planned.temporal_conflict AND planned.effective_from IS NULL AND planned.effective_to IS NULL
          AND company.organization_kind = 'documented_organization'
          AND planned.normalized_title <> '' AND company.normalized_name <> ''
          AND ((planned.position_kind = 'professional_affiliation' AND company.sector = 'private'
                AND (employer.visibility, employer.assertion_kind, employer.locator) =
                    ('restricted', 'assertion', proposal.locator))
              OR (starts_with(notice.version, 'responses:')
              -- The current admitted opinion supplies a lead. The independent report and legal proof still establish it.
              AND company.sector IN ('unknown', 'private')
              AND starts_with(proposal.locator, 'Citation localisée, page ')
              AND starts_with(employer.locator, 'Citation localisée, page ')
              AND proposal.locator !~ '(^|\n)Citation (non résolue|proposée),'
              AND employer.locator !~ '(^|\n)Citation (non résolue|proposée),'
              AND ((employer.visibility, employer.assertion_kind) = ('restricted', 'assertion') OR EXISTS (
                  SELECT FROM ingestion.public_observation_by_id(employer.id) AS published
                  WHERE published.assertion_kind = 'official_record'
              ))
              AND EXISTS (
                  SELECT FROM knowledge.document_analysis_binding AS binding
                  JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                  WHERE (binding.admitted_batch_id, binding.kind, binding.request_key, binding.document_sha256) =
                        (batch.id, batch.source, batch.publication_scope, notice.sha256)
                    AND notice.version IN (binding.document_version,
                        binding.document_version || ':capture:' || batch.revision::text)
                    AND binding.withdrawn_at IS NULL AND attempt.status = 'response_received'
                    AND attempt.payload_redacted_at IS NULL
              )))
          -- Restricted observations participate only as the link between the public opinion and the independent report.
          AND NOT EXISTS (
              SELECT FROM (VALUES (proposal.id, proposal.external_id, proposal.source_record_id),
                                  (employer.id, employer.external_id, employer.source_record_id)) AS piece(id, external_id, source_record_id)
              WHERE EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawal
                  WHERE withdrawal.source = batch.source AND (
                      (withdrawal.scope = 'observation' AND withdrawal.external_id IN (piece.external_id, piece.source_record_id))
                      OR (withdrawal.scope = 'document' AND withdrawal.external_id IN (notice.url, batch.publication_scope))
                  )
              ) OR EXISTS (
                  SELECT FROM ingestion.observation_withdrawal_key AS key
                  JOIN ingestion.withdrawal AS withdrawal
                    ON (withdrawal.source, withdrawal.scope, withdrawal.external_id) = (batch.source, key.scope, key.external_id)
                  WHERE key.observation_id = piece.id
              ) OR EXISTS (
                  SELECT FROM ingestion.observation_exclusion_group AS membership
                  JOIN ingestion.withdrawal_group AS withdrawn ON (withdrawn.source, withdrawn.group_key) = (batch.source, membership.group_key)
                  WHERE membership.observation_id = piece.id
                    AND NOT (coalesce(membership.member_key, piece.external_id) = ANY (withdrawn.retained_keys))
              ) OR EXISTS (
                  SELECT FROM ingestion.observation_document AS linked
                  JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                  WHERE linked.observation_id = piece.id
              )
          )
    );
$$;
