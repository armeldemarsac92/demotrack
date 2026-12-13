using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class EnrichmentAdmission
{
    public static async Task QueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, long previousRevision, Guid[] projectedBatchIds, bool rebuild, CancellationToken token)
    {
        if (message.Source == JorfConnector.Source)
        {
            if (projectedBatchIds.Length == 0)
                return;

            await connection.ExecuteAsync(new CommandDefinition(RecheckOpinionsWithNewAppointments, new
            {
                importIds = projectedBatchIds,
                mobilityVersion = HatvpMobilityOpinionObservations.MappingVersion
            }, transaction, cancellationToken: token));
            return;
        }

        var candidates = message.Source switch
        {
            DilaConnector.Source or LobbyingConnector.Source => DirectoryCandidates,
            DecpConnector.Source => ProcurementCandidates,
            CanonicalBodaccMandates.Source => ConfirmedMandateCandidate,
            EthicsConnector.Source => MobilityOpinionCandidates,
            HatvpConnector.Source => $"""
                SELECT 'bodacc', eligible.PositionKey, @Revision, 20
                FROM ingestion.position_observation AS role
                CROSS JOIN LATERAL (
                    SELECT candidate.PositionKey, candidate.request_hash
                    FROM ({CanonicalBodaccMandates.EligibleMandates}) AS candidate
                    WHERE (candidate.PositionObservationId, candidate.batch_id) = (role.observation_id, role.batch_id)
                    LIMIT 1
                ) AS eligible
                WHERE role.batch_id = @ImportId AND role.position_kind = 'management'
                  -- Limit the batch scan to matching roles before checking their projected identities.
                  AND lower(btrim(role.title)) = ANY (ARRAY(SELECT normalized_title FROM ingestion.bodacc_mandate_title_alias))
                  AND NOT EXISTS (
                    SELECT FROM ingestion.source_scope AS scope
                    JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                        = (scope.source, scope.scope, scope.revision)
                    JOIN ingestion.bodacc_mandate_check AS mandate ON mandate.batch_id = batch.id
                    WHERE scope.source = 'bodacc' AND scope.scope = eligible.PositionKey
                      AND mandate.request_hash = eligible.request_hash
                )
                ORDER BY 2
                """,
            _ => null
        };
        if (candidates is null)
            return;

        await connection.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority, admission_event_id)
            SELECT candidate.*, @AdmissionEventId FROM ({candidates}) AS candidate(kind, request_key, input_revision, priority)
            ORDER BY candidate.request_key
            ON CONFLICT (kind, request_key) DO UPDATE
            SET (input_revision, admission_event_id, priority, next_attempt_at, lease_token, lease_expires_at, attempts, outcome) = (
                SELECT CASE WHEN restart THEN EXCLUDED.input_revision ELSE existing.input_revision END,
                       CASE WHEN NOT restart THEN existing.admission_event_id
                            WHEN EXCLUDED.priority >= existing.priority THEN EXCLUDED.admission_event_id END,
                       GREATEST(existing.priority, EXCLUDED.priority),
                       CASE WHEN restart THEN LEAST(existing.next_attempt_at, EXCLUDED.next_attempt_at)
                            ELSE existing.next_attempt_at END,
                       CASE WHEN NOT restart THEN existing.lease_token END,
                       CASE WHEN NOT restart THEN existing.lease_expires_at END,
                       CASE WHEN restart THEN 0 ELSE existing.attempts END,
                       CASE WHEN NOT restart THEN existing.outcome END
                FROM (SELECT COALESCE(({CanRestart}), false) AS restart) AS admission
            )
            WHERE EXCLUDED.priority > existing.priority OR ({CanRestart})
            """, new
            {
                message.ImportId, message.Revision, previousRevision,
                AdmissionEventId = rebuild ? (Guid?)null : message.EventId,
                today = DateOnly.FromDateTime(DateTime.UtcNow)
            },
            transaction, cancellationToken: token));
    }

    private const string CanRestart = """
        EXCLUDED.input_revision > existing.input_revision AND (
            existing.kind = 'bodacc' OR (
                existing.lease_token IS NULL AND (
                    existing.outcome = 'unattested' OR (
                        existing.next_attempt_at IS NULL AND existing.outcome <> 'withdrawn'
                    )
                )
            )
        )
        """;

    private const string DirectoryCandidates = """
        SELECT 'entreprises', candidate.siren, max(candidate.document_id), max(candidate.priority)
        FROM (
            SELECT substr(identifier, 7) AS siren, batch.document_id, 20 AS priority
            FROM ingestion.organization_observation AS organization
            JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
            JOIN ingestion.source AS active ON active.key = batch.source AND active.revision = batch.revision
            CROSS JOIN LATERAL (
                SELECT 1 FROM ingestion.public_observation
                WHERE id = organization.observation_id AND assertion_kind IN ('official_record', 'declaration')
                LIMIT 1
            ) AS proof
            CROSS JOIN LATERAL unnest(organization.registry_identifiers) AS registry(identifier)
            WHERE organization.batch_id = @ImportId AND identifier ~ '^siren:[0-9]{9}$'
            UNION ALL
            SELECT client.identifier, client.document_id, 15
            FROM read_model.lobbying_client_siren AS client WHERE client.batch_id = @ImportId
        ) AS candidate
        GROUP BY candidate.siren
        ORDER BY candidate.siren
        """;

    private const string ProcurementCandidates = """
        SELECT DISTINCT 'entreprises', party.siren, batch.document_id, 10
        FROM read_model.public_contract_party AS party
        JOIN ingestion.batch AS batch ON batch.id = party.batch_id
        WHERE party.batch_id = @ImportId AND party.identifier_valid AND party.siren IS NOT NULL
        ORDER BY 2
        """;

    private const string ConfirmedMandateCandidate = """
        SELECT 'entreprises', mandate.siren, batch.document_id, 30
        FROM ingestion.verified_bodacc_mandate AS mandate
        JOIN ingestion.batch AS batch ON batch.id = mandate.batch_id
        WHERE batch.id = @ImportId
        """;

    private const string MobilityOpinionCandidates = """
        SELECT 'hatvp-mobility-opinions', proof.external_id, batch.document_id,
               ingestion.mobility_opinion_enrichment_priority(opinion.opinion_on, @today)
        FROM ingestion.ethics_opinion_observation AS opinion
        JOIN ingestion.batch AS batch ON batch.id = opinion.batch_id
        JOIN ingestion.source AS source ON (source.key, source.revision) = (batch.source, batch.revision)
        CROSS JOIN LATERAL (
            SELECT visible.external_id FROM ingestion.public_observation AS visible
            WHERE visible.id = opinion.observation_id
            LIMIT 1
        ) AS proof
        WHERE opinion.batch_id = @ImportId AND opinion.category IN (
            'Reconversion professionnelle (agent)', 'Reconversion professionnelle (resp.)', 'Création / reprise d''entreprise')
          -- A new catalogue can change ordering hints without providing new input for a PDF check.
          AND (NOT EXISTS (
              SELECT FROM knowledge.enrichment_request AS existing
              WHERE (existing.kind, existing.request_key) = ('hatvp-mobility-opinions', proof.external_id)
          ) OR NOT EXISTS (
              SELECT FROM ingestion.batch AS previous
              JOIN ingestion.observation AS reference ON (reference.batch_id, reference.external_id) = (previous.id, proof.external_id)
              JOIN ingestion.ethics_opinion_observation AS prior ON prior.observation_id = reference.id
              WHERE (previous.source, previous.revision, previous.publication_scope) = ('ethics', @previousRevision, '')
                AND (prior.opinion_number, prior.opinion_on, prior.category, prior.outcome, prior.reference_url)
                    IS NOT DISTINCT FROM (opinion.opinion_number, opinion.opinion_on, opinion.category, opinion.outcome, opinion.reference_url)
          ))
        ORDER BY 2
        """;

    private const string RecheckOpinionsWithNewAppointments = """
        WITH new_appointments AS MATERIALIZED (
            SELECT position.normalized_name, decision.effective_on, decision.published_on
            FROM ingestion.nominal_decision_observation AS decision
            JOIN read_model.projected_nominal_decision AS position ON position.observation_id = decision.observation_id
            JOIN read_model.cabinet_appointment_issuer AS proof ON proof.observation_id = decision.observation_id
            WHERE decision.batch_id = ANY(@importIds) AND decision.decision_kind = 'nomination'
              AND decision.cabinet_issuer IS NOT NULL AND decision.effective_on IS NOT NULL
        ), affected AS (
            SELECT DISTINCT scope.scope
            FROM new_appointments AS appointment
            JOIN ingestion.source AS source ON source.key = 'ethics'
            JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) =
                (source.key, source.revision)
            JOIN ingestion.batch AS catalogue ON (catalogue.source, catalogue.revision, catalogue.publication_scope) =
                (projected.source, projected.revision, '')
            JOIN ingestion.ethics_opinion_observation AS opinion
                ON (opinion.batch_id, opinion.normalized_subject_name) = (catalogue.id, appointment.normalized_name)
                AND opinion.opinion_on >= appointment.effective_on AND opinion.opinion_on > appointment.published_on
            CROSS JOIN LATERAL ingestion.public_observation_by_id(opinion.observation_id) AS reference
            JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('hatvp-mobility-opinions', reference.external_id)
            JOIN ingestion.batch AS checked ON (checked.source, checked.publication_scope, checked.revision) =
                (scope.source, scope.scope, scope.revision)
            JOIN ingestion.document AS edition ON edition.id = checked.document_id
            WHERE substring(edition.version FROM '^rules:([0-9]+):')::integer < @mobilityVersion
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawn
                  WHERE withdrawn.source = scope.source AND (
                      (withdrawn.scope = 'document' AND withdrawn.external_id = ANY (
                          ingestion.document_withdrawal_keys(scope.source, edition.external_id, edition.version, edition.sha256)
                          || ARRAY[edition.url, scope.scope]
                      )) OR (withdrawn.scope = 'observation' AND withdrawn.external_id = scope.scope)
                  )
              )
        )
        UPDATE knowledge.enrichment_request AS request
        SET next_attempt_at = statement_timestamp(), admission_event_id = NULL
        FROM affected
        WHERE (request.kind, request.request_key) = ('hatvp-mobility-opinions', affected.scope)
          AND request.outcome = 'no-documentary-claim' AND request.lease_token IS NULL
          AND request.next_attempt_at > statement_timestamp()
        """;
}
