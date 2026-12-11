using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class LobbyingDocumentaryIdentityProjection
{
    private const string Method = IdentityResolution.DocumentedLobbyingCareer;
    private const int Version = 1;
    private const int EmployerLookupPriority = 90;
    private const string StagedCareerSavepoint = "staged_lobbying_careers";

    private static bool UsesSource(string source) => source is
        LobbyingConnector.Source or HistoricalManualSources.DocumentedTransitions or JorfConnector.Source
        or AssembleeConnector.Source or AssembleeConnector.ArchiveSource or AssembleeVotes.Source
        or DilaConnector.Source or HatvpConnector.Source or SenatConnector.Source or SenatVotes.Source
        or EthicsConnector.Source or HatvpMobilityOpinionObservations.Source or AssembleeHearingConnector.Source
        or EntrepriseConnector.Source or EmployerAffiliationConnector.Source;

    public static async Task RefreshPublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, string scope, long previousRevision, bool upstreamChanged,
        CancellationToken token, bool rebuild = false)
    {
        if (message.Source == LobbyingConnector.Source && scope.Length == 0 && !rebuild)
        {
            await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + """

                INSERT INTO knowledge.registry_followup AS pending (kind, event_id, other_inputs_changed)
                SELECT kind, @EventId, kind = 'careers'
                    AND EXISTS (SELECT FROM knowledge.lobbying_career_recheck)
                    AND NOT EXISTS (SELECT FROM knowledge.registry_followup WHERE kind = 'careers')
                FROM (VALUES ('directory'), ('careers')) AS requested(kind)
                ON CONFLICT (kind) DO UPDATE SET event_id = EXCLUDED.event_id,
                    attempts = 0, next_attempt_at = statement_timestamp(), failed_at = NULL
                WHERE pending.event_id IS DISTINCT FROM EXCLUDED.event_id;

                SELECT knowledge.retain_lobbying_career_recheck(false, (
                    SELECT event_id FROM knowledge.documentary_request_admission_event()
                    WHERE event_id = @EventId
                ), true);
                """, new { message.EventId }, transaction, cancellationToken: token));
            return;
        }

        if (rebuild && message.Source == LobbyingConnector.Source && scope.Length == 0)
            await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock + """

                UPDATE knowledge.registry_followup SET event_id = @EventId, other_inputs_changed = true,
                    attempts = 0, next_attempt_at = statement_timestamp(), failed_at = NULL
                WHERE kind = 'careers' AND (event_id <> @EventId OR failed_at IS NOT NULL);
                """, new { message.EventId }, transaction, cancellationToken: token));

        if (upstreamChanged || (scope.Length == 0 && UsesSource(message.Source)) ||
            ((scope.Length == 0 || previousRevision != 0) &&
             await ResumesDeferredRefreshAsync(connection, transaction, message.Source, token)))
        {
            await RefreshAsync(connection, transaction, token, rebuild);
            return;
        }

        var changes = await connection.QuerySingleAsync<PublicationChanges>(new CommandDefinition(ReadPublicationChanges,
            new { message.ImportId, message.Source, message.Revision, scope, previousRevision, Method, Version, EmployerLookupPriority },
            transaction, cancellationToken: token));
        if (changes.Recheck)
            await RefreshAsync(connection, transaction, token, rebuild);
        else if (changes.MentionObservationIds.Length != 0 &&
            await HasMatchingDocumentaryMentionsAsync(connection, transaction, changes.MentionObservationIds,
                previousRevision != 0, token))
            await RefreshAsync(connection, transaction, token, rebuild,
                new ReportPublication(message.Source, scope, message.Revision, previousRevision, changes.MentionObservationIds));
    }

    private static async Task<bool> HasMatchingDocumentaryMentionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long[] mentions, bool replacesEdition, CancellationToken token)
    {
        // A concurrent opinion may have projected the applicant while this report was being published.
        // Under Read Committed, the query after the lock takes a new snapshot.
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasMatchingDocumentaryMentions,
            new { mentions, replacesEdition }, transaction, cancellationToken: token));
    }

    public static async Task RefreshSourceChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] sources, bool upstreamChanged, CancellationToken token)
    {
        if (upstreamChanged || await DependsOnSourcesAsync(connection, transaction, sources, token))
            await RefreshAsync(connection, transaction, token);
    }

    internal static async Task<bool> DependsOnSourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] sources, CancellationToken token) =>
        sources.Any(UsesSource) || await connection.ExecuteScalarAsync<bool>(new CommandDefinition(HasDocumentaryAffiliations,
            new { sources }, transaction, cancellationToken: token));

    public static async Task RefreshParliamentaryProofChangesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        bool governmentDependency, bool parliamentaryChange, CancellationToken token)
    {
        // A government dossier can change the appointment anchor. A parliamentary edge is also
        // evidence for exclusion reachability when a manual identity exclusion is active.
        if (governmentDependency || parliamentaryChange &&
            await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL)",
                transaction: transaction, cancellationToken: token)))
            await RefreshAsync(connection, transaction, token, rebuild: false, publication: null,
                governmentRefresh: governmentDependency);
    }

    public static Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token,
        bool rebuild = false) => RefreshAsync(connection, transaction, token, rebuild, null);

    internal static async Task<bool> RecheckRegistryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid eventId, bool otherInputsChanged, CancellationToken token)
    {
        if (await PublicationPendingAsync(connection, transaction, token))
            return false;

        var repairGraph = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT repair_graph FROM knowledge.lobbying_career_recheck",
            transaction: transaction, cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT set_config('demotrack.projection_event_id', @eventId, true),
                   set_config('demotrack.fact_origin', @origin, true)
            """, new
        {
            eventId = otherInputsChanged || repairGraph ? "" : eventId.ToString(),
            origin = repairGraph ? "rebuild_repair" : otherInputsChanged ? "deferred_recheck" : "observation_batch"
        }, transaction, cancellationToken: token));
        await RefreshAsync(connection, transaction, token, rebuild: false, publication: null, runDeferred: true,
            registryAdmissionEventId: eventId);
        if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT FROM knowledge.lobbying_career_recheck)",
                transaction: transaction, cancellationToken: token)))
            return false;

        await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token);
        await DatedPositionFacts.RefreshPendingAsync(connection, transaction, token);
        await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, token);
        return !await PublicationPendingAsync(connection, transaction, token);
    }

    private static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token, bool rebuild, ReportPublication? publication, bool governmentRefresh = false,
        bool runDeferred = false, Guid? registryAdmissionEventId = null)
    {
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock, transaction: transaction, cancellationToken: token));
        var deferred = await connection.QuerySingleAsync<CareerRecheckContext>(new CommandDefinition("""
            SELECT pending.singleton IS NOT NULL AS Pending, coalesce(pending.repair_graph, false) AS RepairGraph,
                   coalesce(pending.context_unknown, false) AS ContextUnknown,
                   coalesce(pending.context_event_ids, '{}') AS ContextEventIds, event.event_id AS CurrentEventId
            FROM (VALUES (true)) AS requested(singleton)
            LEFT JOIN knowledge.lobbying_career_recheck AS pending USING (singleton)
            LEFT JOIN knowledge.documentary_request_admission_event() AS event ON NOT @rebuild AND NOT @runDeferred
            """, new { rebuild, runDeferred }, transaction, cancellationToken: token));
        var repairGraph = rebuild || deferred.RepairGraph;
        if (deferred.Pending && !rebuild && !runDeferred &&
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.registry_followup SET other_inputs_changed = true,
                    attempts = CASE WHEN failed_at IS NULL THEN attempts ELSE 0 END,
                    next_attempt_at = CASE WHEN failed_at IS NULL THEN next_attempt_at ELSE statement_timestamp() END,
                    failed_at = NULL
                WHERE kind = 'careers'
                """, transaction: transaction, cancellationToken: token)) != 0)
        {
            await RetainDeferredContextAsync(connection, transaction, repairGraph, deferred.CurrentEventId, true, token);
            return;
        }
        if (await PublicationPendingAsync(connection, transaction, token))
        {
            await DeferRefreshAsync(connection, transaction, repairGraph, deferred.CurrentEventId, !runDeferred, token);
            return;
        }

        // A deferred recheck covers changes from more than the publication that resumes it.
        if (deferred.Pending)
        {
            publication = null;
            governmentRefresh = false;
        }
        var anchorEventId = runDeferred && registryAdmissionEventId is { } registryEvent &&
            deferred.ContextEventIds.Contains(registryEvent) ? registryAdmissionEventId : deferred.CurrentEventId;
        if (repairGraph || deferred.ContextUnknown)
            anchorEventId = null;
        var parameters = new
        {
            Method, Version, EmployerLookupPriority, EmployerAffiliationConnector.Source,
            PublicationSource = publication?.Source,
            PublicationScope = publication?.Scope,
            PublicationRevision = publication?.Revision ?? 0,
            PreviousRevision = publication?.PreviousRevision ?? 0,
            Mentions = publication?.Mentions ?? [],
            governmentRefresh,
            anchorEventId,
            deferred.ContextEventIds
        };
        await transaction.SaveAsync(StagedCareerSavepoint, token);
        if (deferred.Pending)
            // Inside the transaction the resolver can use affiliations while their public reads stay gated.
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM knowledge.registry_followup WHERE kind = 'careers'",
                transaction: transaction, cancellationToken: token));
        using (var stage = Telemetry.Activities.StartActivity("canonical.resolve.documentary_candidates"))
        {
            var counts = await connection.QuerySingleAsync<StagedProofCounts>(new CommandDefinition(
                StageProofs, parameters, transaction, cancellationToken: token));
            stage?.SetTag("demotrack.resolution.method", Method);
            stage?.SetTag("demotrack.resolution.staged_candidates", counts.StagedCandidates);
            stage?.SetTag("demotrack.resolution.missing_candidate_legal_proofs", counts.MissingCandidateLegalProofs);
            stage?.SetTag("demotrack.resolution.missing_attested_legal_proofs", counts.MissingAttestedLegalProofs);
            stage?.SetTag("demotrack.resolution.employer_leads", counts.EmployerLeads);
            stage?.SetTag("demotrack.resolution.company_requests_scoped", counts.CompanyRequestsScoped);
        }
        // Changing the request generation clears its old attribution. Attach
        // only the admission verified against the inputs of this generation.
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request AS request
            SET documentary_anchor_event_id = NULL, documentary_proof_groups = NULL,
                documentary_context_event_ids = NULL, documentary_context_observation_ids = NULL
            FROM stale_lobbying_request_admission AS stale
            WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.documentary_input)
                = (stale.kind, stale.request_key, stale.input_revision, stale.documentary_generation, stale.input_hash);

            UPDATE knowledge.enrichment_request AS request
            SET admission_event_id = verified.event_id,
                documentary_anchor_event_id = verified.anchor_event_id,
                documentary_proof_groups = CASE WHEN verified.anchor_event_id IS NOT NULL THEN verified.proof_groups END,
                documentary_context_event_ids = CASE WHEN verified.anchor_event_id IS NOT NULL THEN verified.context_event_ids END,
                documentary_context_observation_ids = CASE WHEN verified.anchor_event_id IS NOT NULL THEN verified.context_observation_ids END
            FROM verified_lobbying_request_admission AS verified
            WHERE (request.kind, request.request_key, request.input_revision, request.documentary_generation, request.documentary_input)
                = (verified.kind, verified.request_key, verified.input_revision, verified.documentary_generation, verified.input_hash);
            """, transaction: transaction, cancellationToken: token));
        var affected = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadAffected,
            parameters, transaction, cancellationToken: token))).ToArray();
        Guid[] searchApplicants = [];
        if (affected.Length > 0)
        {
            searchApplicants = (await connection.QueryAsync<Guid>(new CommandDefinition(ReadSearchApplicants,
                new { affected, Method, Version }, transaction, cancellationToken: token))).ToArray();
            await connection.ExecuteAsync(new CommandDefinition(CaptureConfirmedProofs,
                new { affected, Method, Version }, transaction, cancellationToken: token));
            using var evaluated = await connection.QueryMultipleAsync(new CommandDefinition(ReadCandidates,
                new { affected }, transaction, cancellationToken: token));
            var candidates = (await evaluated.ReadAsync<EvaluatedIdentityCandidate>()).AsList();
            var competitionScopes = (await evaluated.ReadAsync<(long ClaimId, long DecisionId, string? CompetitionScope)>())
                .ToDictionary(row => (row.ClaimId, row.DecisionId), row => row.CompetitionScope);
            // The resolver lock keeps this boundary stable through the shared transition write.
            var previousTransitionId = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT coalesce(max(id), 0) FROM knowledge.identity_resolution_transition",
                transaction: transaction, cancellationToken: token));
            await IdentityResolution.RefreshAsync(connection, transaction, Method, Version, affected, candidates, token, competitionScopes);
            var changedAliases = (await connection.QueryAsync<Guid>(new CommandDefinition(RecordProofs + ReadChangedProofAliases,
                new { Method, Version, previousTransitionId }, transaction, cancellationToken: token))).ToArray();
            if (changedAliases.Length != 0)
                await connection.ExecuteAsync(new CommandDefinition(
                    ReconcileChangedProofs,
                    new { changedAliases }, transaction, cancellationToken: token));
        }

        await connection.ExecuteAsync(new CommandDefinition(RefreshSearchRequests,
            new { searchApplicants }, transaction, cancellationToken: token));

        if (repairGraph)
            await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.repair_graph_documentary_position_pairs()",
                transaction: transaction, cancellationToken: token));

        // Acceptance can advance during any of these reads. Its projection cannot finish under our resolution lock.
        if (await PublicationPendingAsync(connection, transaction, token))
        {
            await transaction.RollbackAsync(StagedCareerSavepoint, token);
            await DeferRefreshAsync(connection, transaction, repairGraph, deferred.CurrentEventId, !runDeferred, token);
        }
        else if (deferred.Pending)
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM knowledge.lobbying_career_recheck",
                transaction: transaction, cancellationToken: token));
        await transaction.ReleaseAsync(StagedCareerSavepoint, token);
    }

    private static async Task<bool> ResumesDeferredRefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token)
    {
        if (!await DependsOnSourcesAsync(connection, transaction, [source], token))
            return false;

        // A concurrent reconciliation may have deferred after this publication started.
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock,
            transaction: transaction, cancellationToken: token));
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (SELECT FROM knowledge.lobbying_career_recheck)
               AND NOT EXISTS (SELECT FROM knowledge.registry_followup WHERE kind = 'careers')
            """,
            transaction: transaction, cancellationToken: token));
    }

    private static async Task<bool> PublicationPendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        var sources = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT accepted.source FROM ingestion.batch AS accepted
            LEFT JOIN knowledge.source_projection AS projected USING (source)
            WHERE accepted.publication_scope = ''
              AND accepted.revision > coalesce(projected.revision, 0)
            UNION
            SELECT accepted.source FROM ingestion.source_scope AS accepted
            JOIN knowledge.scope_projection AS projected USING (source, scope)
            WHERE accepted.revision > projected.revision;
            """, transaction: transaction, cancellationToken: token))).ToArray();
        return sources.Length != 0 && await DependsOnSourcesAsync(connection, transaction, sources, token);
    }

    private static Task RetainDeferredContextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        bool repairGraph, Guid? eventId, bool inputsChanged, CancellationToken token) =>
        connection.ExecuteAsync(new CommandDefinition(
            "SELECT knowledge.retain_lobbying_career_recheck(@repairGraph, @eventId, @inputsChanged)",
            new { repairGraph, eventId, inputsChanged }, transaction, cancellationToken: token));

    private static async Task DeferRefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        bool repairGraph, Guid? eventId, bool inputsChanged, CancellationToken token)
    {
        await RetainDeferredContextAsync(connection, transaction, repairGraph, eventId, inputsChanged, token);
        await connection.ExecuteAsync(new CommandDefinition("""
        UPDATE knowledge.registry_followup SET other_inputs_changed = true WHERE kind = 'careers';
        """, transaction: transaction, cancellationToken: token));
    }

    // Npgsql exposes the array column as System.Array for constructor matching.
    private sealed class CareerRecheckContext
    {
        public bool Pending { get; set; }
        public bool RepairGraph { get; set; }
        public bool ContextUnknown { get; set; }
        public Guid[] ContextEventIds { get; set; } = [];
        public Guid? CurrentEventId { get; set; }
    }

    private sealed class PublicationChanges
    {
        public bool Recheck { get; set; }
        public long[] MentionObservationIds { get; set; } = [];
    }

    private sealed record ReportPublication(string Source, string Scope, long Revision, long PreviousRevision, long[] Mentions);
    private sealed record StagedProofCounts(long StagedCandidates, long MissingCandidateLegalProofs,
        long MissingAttestedLegalProofs, long EmployerLeads, bool CompanyRequestsScoped);

    private const string ReadPublicationChanges = """
        WITH editions AS MATERIALIZED (
            SELECT @ImportId::uuid AS id
            UNION
            SELECT batch.id FROM ingestion.batch AS batch
            WHERE (batch.source, batch.publication_scope) = (@Source, @scope)
              AND (batch.revision = @previousRevision OR (@Source = 'entreprises'
                   AND batch.revision > @previousRevision AND batch.revision < @Revision))
        ), career_roles AS MATERIALIZED (
            SELECT role.observation_id,
                   @scope <> '' AND @Source NOT IN ('documented-transitions', 'hatvp-mobility-opinions', 'employer-affiliation')
                       AND role.affiliation_identity_role IS NOT DISTINCT FROM 'mention'
                       AND role.position_kind IN ('institutional_relations', 'professional_affiliation')
                       AND role.temporal_status IN ('unknown', 'observed_current') AS documentary_mention
            FROM editions
            JOIN ingestion.position_observation AS role ON role.batch_id = editions.id
            WHERE role.position_kind IN ('ministerial_cabinet', 'institutional_relations',
                                         'lobbying_representative', 'registered_management')
               OR (role.position_kind = 'professional_affiliation' AND role.temporal_status IN ('planned', 'observed_current'))
               OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'unknown'
                   AND role.affiliation_identity_role = 'mention' AND role.source_published_on IS NOT NULL
                   AND EXISTS (SELECT FROM ingestion.observation AS assertion
                               WHERE assertion.id = role.observation_id AND assertion.assertion_kind = 'declaration'))
               OR (role.affiliation_identity_role = 'mention' AND role.affiliation_hearing_on IS NOT NULL
                   AND role.position_kind = 'professional_affiliation'
                   AND role.normalized_title IN ('directeur general', 'directrice generale'))
        ), usage_name_changes AS MATERIALIZED (
            SELECT registry.alias_observation_id, registry.canonical_observation_id, registry.siren,
                   unit.normalized_name AS changed_legal_name,
                   read_model.mobility_employer_label_key(registration.usage_name) AS label
            FROM editions
            JOIN ingestion.organization_observation AS unit ON unit.batch_id = editions.id
                AND unit.organization_kind = 'legal_unit' AND unit.registry_identifiers = ARRAY['siren:' || @scope]
            JOIN ingestion.organization_observation AS registration ON registration.organization_kind = 'registered_interest_organization'
                AND registration.usage_name IS NOT NULL AND (
                    registration.registry_identifiers = unit.registry_identifiers OR
                    read_model.mobility_employer_label_key(registration.usage_name) = read_model.mobility_employer_label_key(unit.display_name)
                )
            JOIN read_model.lobbying_legal_unit_identity_evidence AS registry ON registry.alias_observation_id = registration.observation_id
            WHERE @Source = 'entreprises'
        )
        SELECT (EXISTS (
            SELECT FROM career_roles AS role WHERE role.documentary_mention IS NOT TRUE
        ) OR (EXISTS (
            SELECT FROM editions
            JOIN ingestion.organization_observation AS unit ON unit.batch_id = editions.id
            WHERE unit.organization_kind = 'legal_unit' AND unit.registry_identifiers = ARRAY['siren:' || @scope]
        ) AND (EXISTS (
            SELECT FROM knowledge.enrichment_request
            WHERE (kind, request_key) = ('entreprises', @scope) AND priority >= @EmployerLookupPriority
        ) OR EXISTS (
            SELECT FROM knowledge.identity_candidate
            WHERE (method, rule_version, reference_id) = (@Method, @Version, 'siren:' || @scope)
        ) OR EXISTS (
            SELECT FROM editions
            JOIN ingestion.organization_observation AS unit ON unit.batch_id = editions.id
                AND unit.organization_kind = 'legal_unit'
            JOIN ingestion.organization_observation AS planned ON planned.acronym IN (unit.acronym, upper(unit.normalized_name))
                AND planned.organization_kind = 'documented_organization'
            JOIN ingestion.batch AS opinion ON opinion.id = planned.batch_id AND opinion.source = 'hatvp-mobility-opinions'
            WHERE read_model.graph_scope_is_current(opinion.source, opinion.publication_scope, opinion.revision)
        ) OR EXISTS (
            SELECT FROM usage_name_changes AS changed
            CROSS JOIN LATERAL (
                SELECT FROM knowledge.lobbying_mobility_leads() AS lead
                JOIN knowledge.dated_mobility_affiliation AS report ON report.person_name = lead.normalized_name
                JOIN ingestion.position_observation AS position ON position.observation_id = report.observation_id
                JOIN ingestion.organization_observation AS employer ON employer.observation_id = report.organization_observation_id
                    AND (employer.batch_id, employer.source_entity_id) = (position.batch_id, position.organization_key)
                WHERE (lead.registry_organization_proof, lead.legal_organization_observation_id) =
                      (changed.alias_observation_id, changed.canonical_observation_id)
                  AND (changed.siren <> @scope OR changed.changed_legal_name = lead.company_name)
                  AND employer.normalized_name <> lead.company_name
                  AND report.attested_on > greatest(lead.opinion_date, lead.cabinet_end)
                  AND (knowledge.mobility_title_key(report.normalized_title) = lead.proposed_title
                       OR (report.professional_publication AND EXISTS (
                           SELECT FROM ingestion.position_observation AS planned
                           WHERE planned.observation_id = lead.planned_role
                             AND knowledge.professional_mobility_title_matches(
                                 report.normalized_title, planned.normalized_title, lead.registry_title)
                       )))
                  AND read_model.mobility_employer_label_key(position.affiliation_organization_label) = changed.label
                LIMIT 1
            ) AS affected
        )))) AS Recheck,
        ARRAY(SELECT observation_id FROM career_roles WHERE documentary_mention) AS MentionObservationIds;
        """;

    private const string HasMatchingDocumentaryMentions = """
        WITH mentions AS MATERIALIZED (
            SELECT role.observation_id, mentioned.normalized_name
            FROM ingestion.position_observation AS role
            LEFT JOIN ingestion.person_observation AS mentioned
                ON (mentioned.batch_id, mentioned.source_entity_id) = (role.batch_id, role.person_key)
            WHERE role.observation_id = ANY(@mentions)
        ), applicants AS MATERIALIZED (
            SELECT DISTINCT applicant.entity_id
            FROM mentions
            JOIN read_model.projected_identity AS applicant ON applicant.normalized_name = mentions.normalized_name
            WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        )
        -- A replacement can remove a competing proof that never became a decision.
        -- An archived proof or an exclusion can still affect links after the opinion disappears.
        SELECT EXISTS (
            SELECT FROM mentions WHERE normalized_name IS NULL
        ) OR EXISTS (
            SELECT FROM knowledge.identity_exclusion WHERE restored_at IS NULL
        ) OR EXISTS (
            SELECT FROM knowledge.lobbying_documented_decision_evidence AS archived
            WHERE (archived.proof).publisher_position_observation_id = ANY(@mentions)
        ) OR (@replacesEdition AND EXISTS (SELECT FROM applicants)) OR EXISTS (
            SELECT FROM applicants
            CROSS JOIN LATERAL knowledge.lobbying_mobility_report_candidates(applicants.entity_id) AS evidence
            JOIN mentions ON mentions.observation_id = (evidence.proof).publisher_position_observation_id
        );
        """;

    private const string HasDocumentaryAffiliations = """
        SELECT EXISTS (
            SELECT FROM ingestion.batch AS batch
            JOIN ingestion.position_observation AS role ON role.batch_id = batch.id
            WHERE batch.source = ANY(@sources) AND role.affiliation_identity_role = 'mention'
              AND ((role.position_kind = 'institutional_relations'
                    AND (role.affiliation_hearing_on IS NOT NULL OR role.source_published_on IS NOT NULL))
                   OR (role.position_kind = 'professional_affiliation' AND role.affiliation_hearing_on IS NOT NULL
                       AND role.normalized_title IN ('directeur general', 'directrice generale'))
                   OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'observed_current'
                       AND role.source_published_on IS NOT NULL)
                   OR (role.position_kind = 'professional_affiliation' AND role.temporal_status = 'unknown'
                       AND EXISTS (SELECT FROM ingestion.observation AS assertion
                                   WHERE assertion.id = role.observation_id AND assertion.assertion_kind = 'declaration')
                       AND role.source_published_on IS NOT NULL))
        )
        """;

    private const string StageProofs = """
        CREATE TEMP TABLE verified_lobbying_request_admission (
            kind text NOT NULL, request_key text NOT NULL, input_revision bigint NOT NULL, documentary_generation bigint NOT NULL,
            input_hash bytea NOT NULL, event_id uuid, anchor_event_id uuid, proof_groups jsonb NOT NULL,
            context_event_ids uuid[] NOT NULL, context_observation_ids bigint[] NOT NULL
        ) ON COMMIT DROP;

        CREATE TEMP TABLE stale_lobbying_request_admission (
            kind text NOT NULL, request_key text NOT NULL, input_revision bigint NOT NULL, documentary_generation bigint NOT NULL,
            input_hash bytea NOT NULL
        ) ON COMMIT DROP;

        CREATE TEMP TABLE lobbying_documentary_evidence ON COMMIT DROP AS
        SELECT proof.evidence AS proof, (proof.evidence).canonical_id, (proof.evidence).alias_id,
               (proof.evidence).canonical_observation_id, (proof.evidence).alias_observation_id,
               (proof.evidence).siren, proof.competition_scope,
               proof.planned_position_observation_id, proof.planned_organization_observation_id,
               proof.legal_organization_observation_id, proof.branch_relationship_observation_id,
               knowledge.lobbying_identity_proof_fingerprint(proof.evidence, proof.planned_position_observation_id,
                   proof.planned_organization_observation_id, proof.legal_organization_observation_id,
                   proof.branch_relationship_observation_id) AS proof_fingerprint,
               proof.identity_dependencies, registry_person.id AS registry_person_observation_id
        FROM knowledge.stage_lobbying_career_candidates(
            @PublicationSource, @PublicationScope, @PublicationRevision, @PreviousRevision, @Mentions,
            @governmentRefresh, scope_government_requests => true, record_identity_dependencies => true) AS proof
        LEFT JOIN LATERAL ingestion.public_observation_by_id(
            knowledge.lobbying_employer_registry_person(proof.evidence)) AS registry_person ON true;

        WITH request_scope AS MATERIALIZED (
            SELECT scope.*, CASE WHEN scope.stage_is_current AND stage.arbitration_initialized
                                 THEN stage.government_request_keys END AS government_request_keys
            FROM knowledge.lobbying_employer_request_scope() AS scope
            LEFT JOIN knowledge.lobbying_report_projection_state AS stage ON stage.singleton
        ), roster_names AS MATERIALIZED (
            SELECT names.normalized_name FROM request_scope AS scope
            CROSS JOIN LATERAL knowledge.lobbying_roster_names_for_sirens(scope.sirens) AS names
            WHERE scope.sirens IS NOT NULL
        ), applicants AS MATERIALIZED (
            SELECT DISTINCT applicant.entity_id
            FROM roster_names AS roster
            JOIN read_model.projected_identity AS applicant USING (normalized_name)
            WHERE applicant.source = 'hatvp-mobility-opinions' AND applicant.kind = 'person'
        ), mobility_leads AS MATERIALIZED (
            SELECT lead.* FROM knowledge.lobbying_mobility_leads() AS lead
            WHERE EXISTS (SELECT FROM request_scope WHERE sirens IS NULL)
            UNION ALL
            SELECT lead.*
            FROM applicants CROSS JOIN request_scope AS scope
            CROSS JOIN LATERAL knowledge.lobbying_mobility_leads(applicants.entity_id) AS lead
            WHERE lead.siren = ANY(scope.sirens)
        ), employer_lookup AS MATERIALIZED (
            SELECT lead.*, request.key AS request_key
            FROM mobility_leads AS lead
            CROSS JOIN LATERAL (VALUES (knowledge.employer_affiliation_request_key(lead.plan_key, lead.siren,
                lead.website_origin, lead.registry_title, lead.proposed_title, lead.legal_organization_observation_id))) AS request(key)
            WHERE request.key IS NOT NULL
        ), request_evidence AS MATERIALIZED (
            SELECT staged.proof, staged.canonical_id, staged.alias_id, staged.siren, staged.planned_position_observation_id,
                   staged.legal_organization_observation_id, staged.branch_relationship_observation_id
            FROM lobbying_documentary_evidence AS staged
            WHERE EXISTS (SELECT FROM request_scope WHERE stage_is_current)
            UNION ALL
            SELECT live.evidence, live.canonical_id, live.alias_id, live.siren, live.planned_position_observation_id,
                   live.legal_organization_observation_id, live.branch_relationship_observation_id
            FROM knowledge.lobbying_documented_candidate AS live
            WHERE EXISTS (SELECT FROM request_scope WHERE NOT stage_is_current)
        ), employer_affiliation_to_check AS MATERIALIZED (
            SELECT request_key, siren, registry_document_id, planned_role, registry_organization_proof, registry_position_proof,
                   legal_organization_observation_id, canonical_id, former_proof, appointment_proof
            FROM employer_lookup AS lead
            WHERE NOT EXISTS (
                SELECT FROM request_evidence AS evidence
                JOIN ingestion.observation AS publisher ON publisher.id = (evidence.proof).publisher_position_observation_id
                JOIN ingestion.batch AS publication ON publication.id = publisher.batch_id
                WHERE ((evidence.planned_position_observation_id, evidence.siren) = (lead.planned_role, lead.siren)
                       AND publication.source <> @Source)
                   OR (publication.source = 'hatvp-mobility-opinions' AND
                       (evidence.canonical_id, evidence.alias_id, (evidence.proof).cabinet_decision_observation_id,
                        (evidence.proof).registry_position_observation_id) =
                       (lead.canonical_id, lead.registry_person, lead.appointment_proof, lead.registry_position_proof))
            )
        ), attested_positions AS MATERIALIZED (
            SELECT DISTINCT assignment.observation_id
            FROM read_model.projected_position AS assignment
            JOIN ingestion.position_observation AS employment ON employment.observation_id = assignment.observation_id
                AND employment.position_kind = 'professional_affiliation' AND employment.temporal_status = 'observed_current'
            JOIN ingestion.person_observation AS applicant ON (applicant.batch_id, applicant.source_entity_id) =
                (employment.batch_id, employment.person_key)
            JOIN roster_names AS roster USING (normalized_name)
            WHERE assignment.source = 'hatvp-mobility-opinions'
        ), attested_leads AS (
            SELECT lead.* FROM knowledge.lobbying_attested_employment_leads() AS lead
            WHERE EXISTS (SELECT FROM request_scope WHERE sirens IS NULL)
            UNION ALL
            SELECT lead.*
            FROM attested_positions AS position CROSS JOIN request_scope AS scope
            CROSS JOIN LATERAL knowledge.lobbying_attested_employment_leads(position.observation_id) AS lead
            WHERE (lead.proof).siren = ANY(scope.sirens)
        ), attested_employment_missing_legal_unit AS MATERIALIZED (
            SELECT (lead.proof).siren, lead.registry_document_id,
                   ARRAY[(lead.proof).publisher_position_observation_id, (lead.proof).registry_organization_observation_id,
                         (lead.proof).registry_position_observation_id] AS proofs,
                   (lead.proof).canonical_id, (lead.proof).former_position_observation_id AS former_proof,
                   (lead.proof).cabinet_decision_observation_id AS appointment_proof
            FROM attested_leads AS lead
            WHERE (lead.proof).publisher_organization_observation_id IS NULL
        ), missing_legal_acronyms AS MATERIALIZED (
            SELECT lead.siren, lead.registry_document_id,
                   ARRAY[lead.planned_role, lead.registry_organization_proof, lead.registry_position_proof,
                         lead.legal_organization_observation_id] AS proofs,
                   lead.canonical_id, lead.former_proof, lead.appointment_proof
            FROM mobility_leads AS lead
            JOIN ingestion.organization_observation AS planned ON planned.observation_id = lead.planned_company
            JOIN ingestion.organization_observation AS legal ON legal.observation_id = lead.legal_organization_observation_id
            WHERE planned.acronym IS NOT NULL AND legal.acronym IS NULL
        ), missing_legal_units AS (
            SELECT candidate.siren, batch.document_id,
                   array_remove(ARRAY[candidate.planned_position_observation_id, organization.observation_id,
                         (candidate.proof).registry_position_observation_id, candidate.branch_relationship_observation_id],
                       NULL) AS proofs,
                   candidate.canonical_id, (candidate.proof).former_position_observation_id AS former_proof,
                   (candidate.proof).cabinet_decision_observation_id AS appointment_proof
            FROM request_evidence AS candidate
            CROSS JOIN request_scope AS scope
            JOIN ingestion.organization_observation AS organization
                ON organization.observation_id = (candidate.proof).registry_organization_observation_id
            JOIN ingestion.batch AS batch ON batch.id = organization.batch_id
            WHERE candidate.planned_position_observation_id IS NOT NULL AND candidate.legal_organization_observation_id IS NULL
              AND (scope.sirens IS NULL OR candidate.siren = ANY(scope.sirens))
            UNION ALL
            SELECT siren, registry_document_id, ARRAY[planned_role, registry_organization_proof, registry_position_proof],
                   canonical_id, former_proof, appointment_proof
            FROM mobility_leads
            WHERE legal_organization_observation_id IS NULL
            UNION ALL
            SELECT * FROM attested_employment_missing_legal_unit
            UNION ALL
            SELECT * FROM missing_legal_acronyms
        ), inputs AS MATERIALIZED (
            SELECT 'entreprises' AS kind, siren AS request_key, document_id, proofs, canonical_id, former_proof, appointment_proof
            FROM missing_legal_units
            UNION ALL
            SELECT @Source, request_key, registry_document_id,
                   ARRAY[planned_role, registry_organization_proof, registry_position_proof, legal_organization_observation_id],
                   canonical_id, former_proof, appointment_proof
            FROM employer_affiliation_to_check WHERE legal_organization_observation_id IS NOT NULL
        ), lead_context AS MATERIALIZED (
            SELECT lead.*, knowledge.documentary_nominal_admission_event(canonical_id, former_proof, appointment_proof) AS event_id
            FROM (SELECT DISTINCT canonical_id, former_proof, appointment_proof FROM inputs) AS lead
        ), grouped_inputs AS (
            SELECT kind, request_key, max(document_id) AS input_revision,
                   jsonb_agg(DISTINCT proofs ORDER BY proofs) AS proof_groups,
                   CASE WHEN bool_and(EXISTS (
                       SELECT FROM ingestion.observation AS witness
                       WHERE witness.id = ANY(inputs.proofs) AND witness.batch_id = event.import_id
                   )) THEN event.event_id END AS event_id,
                   bool_and(premise.event_id IS NOT NULL) AS prerequisites_known,
                   array_agg(DISTINCT premise.event_id) AS nominal_event_ids,
                   array_agg(DISTINCT former_proof) || array_agg(DISTINCT appointment_proof) AS observation_ids
            FROM inputs
            LEFT JOIN lead_context AS premise USING (canonical_id, former_proof, appointment_proof)
            LEFT JOIN knowledge.documentary_request_admission_event() AS event ON true
            GROUP BY kind, request_key, event.event_id
        ), request_admissions AS MATERIALIZED (
            SELECT *, sha256(convert_to(proof_groups::text, 'UTF8')) AS documentary_input,
                   CASE WHEN prerequisites_known THEN @anchorEventId::uuid END AS anchor_event_id,
                   ARRAY(SELECT DISTINCT context_id FROM unnest(@ContextEventIds::uuid[] || nominal_event_ids) AS context(context_id)
                         WHERE context_id IS DISTINCT FROM @anchorEventId::uuid ORDER BY context_id) AS context_event_ids,
                   ARRAY(SELECT DISTINCT observation_id FROM unnest(observation_ids) AS witness(observation_id)
                         ORDER BY observation_id) AS context_observation_ids
            FROM grouped_inputs
        ), admitted AS (
            INSERT INTO knowledge.enrichment_request AS existing
                (kind, request_key, input_revision, priority, documentary_input)
            SELECT kind, request_key, input_revision, @EmployerLookupPriority, documentary_input
            FROM request_admissions ORDER BY kind, request_key
            ON CONFLICT (kind, request_key) DO UPDATE
            SET (documentary_input, documentary_generation, admission_event_id, priority, input_revision, next_attempt_at, attempts, outcome) = (
                SELECT EXCLUDED.documentary_input, existing.documentary_generation + 1,
                       NULL::uuid,
                       GREATEST(existing.priority, EXCLUDED.priority), GREATEST(existing.input_revision, EXCLUDED.input_revision),
                       CASE WHEN restart THEN statement_timestamp() ELSE existing.next_attempt_at END,
                       CASE WHEN restart OR existing.lease_token IS NOT NULL THEN 0 ELSE existing.attempts END,
                       CASE WHEN restart THEN NULL ELSE existing.outcome END
                FROM (VALUES (existing.lease_token IS NULL AND (
                    existing.next_attempt_at IS NULL OR existing.outcome = 'unattested' OR (
                        existing.kind = 'entreprises' AND existing.outcome = 'checked'
                        AND EXISTS (SELECT FROM missing_legal_acronyms AS pending WHERE pending.siren = existing.request_key)
                    )
                ))) AS admission(restart)
            )
            WHERE existing.documentary_input IS DISTINCT FROM EXCLUDED.documentary_input
              AND existing.outcome IS DISTINCT FROM 'withdrawn'
            RETURNING kind, request_key, input_revision, documentary_generation, documentary_input
        ), verified_admissions AS (
            INSERT INTO verified_lobbying_request_admission (
                kind, request_key, input_revision, documentary_generation, input_hash, event_id, anchor_event_id, proof_groups,
                context_event_ids, context_observation_ids
            )
            SELECT proposed.kind, proposed.request_key, admitted.input_revision, admitted.documentary_generation,
                   admitted.documentary_input, proposed.event_id,
                   CASE WHEN proposed.anchor_event_id IS NOT NULL
                          AND ingestion.documentary_admission_proofs_match(proposed.proof_groups, admitted.documentary_input)
                        THEN proposed.anchor_event_id END,
                   proposed.proof_groups, proposed.context_event_ids, proposed.context_observation_ids
            FROM request_admissions AS proposed
            JOIN admitted USING (kind, request_key)
            WHERE proposed.event_id IS NOT NULL OR proposed.anchor_event_id IS NOT NULL
        ), stale_admissions AS (
            -- The queue hash predates the appointment premises. Clear stale attribution after the upsert locks its rows.
            INSERT INTO stale_lobbying_request_admission (kind, request_key, input_revision, documentary_generation, input_hash)
            SELECT existing.kind, existing.request_key, existing.input_revision, existing.documentary_generation, existing.documentary_input
            FROM request_admissions AS current
            JOIN knowledge.enrichment_request AS existing ON (existing.kind, existing.request_key, existing.documentary_input)
                = (current.kind, current.request_key, current.documentary_input)
            WHERE existing.documentary_anchor_event_id IS NOT NULL
              AND (NOT current.prerequisites_known
                   OR existing.documentary_context_observation_ids IS DISTINCT FROM current.context_observation_ids
                   OR NOT current.nominal_event_ids <@ (existing.documentary_context_event_ids
                                                       || existing.documentary_anchor_event_id))
        ), cleared AS (
            -- A shared SIREN request can still be needed by another source.
            UPDATE knowledge.enrichment_request AS existing
            SET documentary_input = NULL,
                admission_event_id = NULL,
                documentary_generation = documentary_generation + (kind = @Source)::integer,
                next_attempt_at = CASE WHEN kind = @Source AND lease_token IS NULL THEN NULL ELSE next_attempt_at END,
                attempts = CASE WHEN kind = @Source THEN 0 ELSE attempts END,
                outcome = CASE WHEN kind = @Source AND lease_token IS NULL THEN 'lead-unavailable' ELSE outcome END
            FROM request_scope AS scope
            WHERE existing.kind IN ('entreprises', @Source) AND existing.documentary_input IS NOT NULL
              AND existing.outcome IS DISTINCT FROM 'withdrawn'
              AND (scope.sirens IS NULL OR CASE WHEN existing.kind = 'entreprises' THEN existing.request_key = ANY(scope.sirens)
                                              ELSE EXISTS (SELECT FROM employer_lookup AS lead
                                                           WHERE lead.request_key = existing.request_key)
                                                OR EXISTS (SELECT FROM unnest(scope.government_request_keys) AS key
                                                           WHERE key.employer_request_key = existing.request_key) END)
              AND NOT EXISTS (SELECT FROM inputs WHERE (inputs.kind, inputs.request_key) = (existing.kind, existing.request_key))
        ), invalidated AS (
            -- A live queue refresh may consume a different evidence edition than the staged arbitration.
            UPDATE knowledge.lobbying_report_projection_state
            SET arbitration_initialized = false, request_keys_initialized = false, scoped_applicants = NULL,
                employer_request_sirens = NULL, government_request_keys = NULL
            WHERE singleton AND EXISTS (SELECT FROM request_scope WHERE NOT stage_is_current)
        ), missing_proofs AS (
            DELETE FROM lobbying_documentary_evidence
            WHERE planned_position_observation_id IS NOT NULL AND legal_organization_observation_id IS NULL
            RETURNING 1
        )
        SELECT (SELECT count(*) FROM lobbying_documentary_evidence) AS StagedCandidates,
               (SELECT count(*) FROM missing_proofs) AS MissingCandidateLegalProofs,
               (SELECT count(*) FROM attested_employment_missing_legal_unit) AS MissingAttestedLegalProofs,
               (SELECT count(*) FROM employer_affiliation_to_check WHERE legal_organization_observation_id IS NOT NULL) AS EmployerLeads,
               (SELECT sirens IS NOT NULL FROM request_scope) AS CompanyRequestsScoped;
        """;

    private const string ReadAffected = """
        WITH active_candidates AS MATERIALIZED (
            SELECT claimant_id, subject_id, claim_observation_id, decision_observation_id, state, competition_scope
            FROM knowledge.identity_candidate
            WHERE (method, rule_version) = (@Method, @Version) AND state <> 'superseded'
        ), evaluated_candidates AS (
            SELECT canonical_id AS claimant_id, alias_id AS subject_id,
                   canonical_observation_id AS claim_observation_id, alias_observation_id AS decision_observation_id,
                   proof_fingerprint, competition_scope, false AS force_recheck
            FROM lobbying_documentary_evidence
        )
        """ + IdentityResolution.DocumentaryCandidateChanges + """

        SELECT claimant_id FROM changed_documentary_candidates
        UNION
        SELECT staged.canonical_id FROM lobbying_documentary_evidence AS staged
        JOIN active_candidates AS decision ON (decision.claim_observation_id, decision.decision_observation_id) =
            (staged.canonical_observation_id, staged.alias_observation_id)
        WHERE decision.state = 'confirmed' AND NOT EXISTS (
            SELECT FROM knowledge.lobbying_confirmed_decision_evidence AS link
            WHERE (link.canonical_id, link.alias_id) = (staged.canonical_id, staged.alias_id) AND link.proof = staged.proof
        );
        """;

    private const string ReadCandidates = """
        SELECT canonical_id AS ClaimantId, alias_id AS SubjectId, canonical_observation_id AS ClaimObservationId,
               alias_observation_id AS DecisionObservationId, 'siren:' || siren AS ReferenceId,
               NULL::bigint AS ContradictionObservationId, proof_fingerprint AS ProofFingerprint
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);

        SELECT canonical_observation_id, alias_observation_id, competition_scope
        FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected);
        """;

    private const string ReadSearchApplicants = """
        WITH claimants AS MATERIALIZED (
            SELECT unnest(@affected) AS id
            WHERE EXISTS (SELECT FROM knowledge.lobbying_report_projection_state WHERE scoped_applicants IS NOT NULL)
        ), endpoints AS MATERIALIZED (
            SELECT id FROM claimants
            UNION
            SELECT staged.alias_id FROM lobbying_documentary_evidence AS staged
            WHERE staged.canonical_id IN (SELECT id FROM claimants)
            UNION
            SELECT prior.subject_id FROM knowledge.identity_candidate AS prior
            WHERE (prior.method, prior.rule_version) = (@Method, @Version) AND prior.state <> 'superseded'
              AND prior.claimant_id IN (SELECT id FROM claimants)
        )
        SELECT id FROM claimants
        UNION
        SELECT staged.canonical_id FROM lobbying_documentary_evidence AS staged
        WHERE staged.canonical_id IN (SELECT id FROM endpoints) OR staged.alias_id IN (SELECT id FROM endpoints)
        UNION
        SELECT prior.claimant_id FROM knowledge.identity_candidate AS prior
        WHERE (prior.method, prior.rule_version) = (@Method, @Version) AND prior.state <> 'superseded'
          AND (prior.claimant_id IN (SELECT id FROM endpoints) OR prior.subject_id IN (SELECT id FROM endpoints));
        """;

    private const string RefreshSearchRequests = """
        SELECT knowledge.refresh_staged_professional_affiliation_search_requests(
            ARRAY(
                SELECT ROW((staged.proof).*, staged.proof, staged.competition_scope, staged.planned_position_observation_id,
                           staged.planned_organization_observation_id, staged.legal_organization_observation_id,
                           staged.branch_relationship_observation_id)::knowledge.lobbying_documented_candidate
                FROM lobbying_documentary_evidence AS staged
            ), @searchApplicants
        );
        """;

    private const string RecordProofs = """
        CREATE TEMP TABLE lobbying_documentary_transitions ON COMMIT DROP AS
        SELECT transition.id, staged.*
        FROM lobbying_documentary_evidence AS staged
        CROSS JOIN LATERAL knowledge.identity_proof_transition(@Method, @Version,
            staged.canonical_observation_id, staged.alias_observation_id, staged.proof_fingerprint) AS transition;

        INSERT INTO knowledge.lobbying_documented_decision_evidence (transition_id, proof)
        SELECT id, proof FROM lobbying_documentary_transitions
        ON CONFLICT DO NOTHING;

        INSERT INTO knowledge.lobbying_mobility_decision_evidence
            (transition_id, planned_position_observation_id, planned_organization_observation_id,
             legal_organization_observation_id, branch_relationship_observation_id)
        SELECT id, planned_position_observation_id, planned_organization_observation_id,
               legal_organization_observation_id, branch_relationship_observation_id
        FROM lobbying_documentary_transitions
        WHERE legal_organization_observation_id IS NOT NULL
        ON CONFLICT DO NOTHING;

        INSERT INTO knowledge.lobbying_employer_registry_person_evidence (transition_id, registry_person_observation_id)
        SELECT id, registry_person_observation_id
        FROM lobbying_documentary_transitions
        WHERE id > @previousTransitionId AND registry_person_observation_id IS NOT NULL;

        INSERT INTO knowledge.identity_resolution_dependency (transition_id, supporting_transition_id)
        SELECT recorded.id, support.id
        FROM lobbying_documentary_transitions AS recorded
        CROSS JOIN LATERAL unnest(recorded.identity_dependencies) AS support(id)
        WHERE recorded.id > @previousTransitionId;
        """;

    private const string CaptureConfirmedProofs = """
        CREATE TEMP TABLE lobbying_rechecked_aliases ON COMMIT DROP AS
        WITH endpoints AS MATERIALIZED (
            SELECT unnest(@affected) AS id
            UNION
            SELECT staged.alias_id FROM lobbying_documentary_evidence AS staged WHERE staged.canonical_id = ANY(@affected)
            UNION
            SELECT prior.subject_id FROM knowledge.identity_candidate AS prior
            WHERE (prior.method, prior.rule_version) = (@Method, @Version) AND prior.state <> 'superseded'
              AND prior.claimant_id = ANY(@affected)
        )
        SELECT alias_id FROM lobbying_documentary_evidence WHERE canonical_id = ANY(@affected)
        UNION
        SELECT prior.subject_id FROM knowledge.identity_candidate AS prior
        WHERE (prior.method, prior.rule_version) = (@Method, @Version) AND prior.state <> 'superseded'
          AND (prior.claimant_id IN (SELECT id FROM endpoints) OR prior.subject_id IN (SELECT id FROM endpoints));

        CREATE TEMP TABLE lobbying_confirmed_before ON COMMIT DROP AS
        SELECT canonical_id, alias_id, proof_fingerprint FROM knowledge.lobbying_confirmed_decision_evidence
        WHERE alias_id IN (SELECT alias_id FROM lobbying_rechecked_aliases);
        """;

    private const string ReadChangedProofAliases = """
        WITH current AS MATERIALIZED (
            SELECT canonical_id, alias_id, proof_fingerprint FROM knowledge.lobbying_confirmed_decision_evidence
            WHERE alias_id IN (SELECT alias_id FROM lobbying_rechecked_aliases)
        ), changed AS (
            (SELECT * FROM lobbying_confirmed_before EXCEPT SELECT * FROM current)
            UNION
            (SELECT * FROM current EXCEPT SELECT * FROM lobbying_confirmed_before)
        )
        SELECT DISTINCT alias_id FROM changed;
        """;

    private const string ReconcileChangedProofs = """
        -- An older worker compares its copy with the newly confirmed proofs.
        -- Invalidate changed aliases so it also reconciles facts on restoration.
        DELETE FROM knowledge.lobbying_documented_identity_link WHERE alias_id = ANY(@changedAliases);
        SELECT knowledge.reconcile_graph_documentary_position_pairs(@changedAliases);
        -- New evidence can change a pair's admissibility without changing the registered edge.
        INSERT INTO knowledge.official_affiliation_link_recheck (alias_id)
        SELECT unnest(@changedAliases) ORDER BY 1 ON CONFLICT DO NOTHING;
        """;
}
