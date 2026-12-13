using System.Data;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalMaintenance(NpgsqlDataSource dataSource, IdentityProjection projection,
    ILogger<CanonicalMaintenance> logger)
{
    private const int NominalEvidenceRecheckBatchSize = 16;
    private const string NominalEvidenceSavepoint = "nominal_evidence_recheck";
    private const string RegistryFollowupSavepoint = "registry_followup";
    private const string CitationRecheckSavepoint = "citation_recheck";

    public async Task RecheckIdentityProofsAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock +
            "SELECT set_config('demotrack.fact_origin', 'startup_recheck', true);",
            transaction: transaction, cancellationToken: token));
        await ExactIdentityResolution.RecheckRegisteredRulesAsync(connection, transaction, token);
        var pending = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "DELETE FROM knowledge.identity_proof_recheck RETURNING requested",
            transaction: transaction, cancellationToken: token));
        var nominalRecheckPending = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            WITH changed_roles AS (
                DELETE FROM knowledge.dated_appointment_rule_recheck RETURNING position_kind
            ), queued AS (
                UPDATE knowledge.dated_appointment_claim AS claim SET pending = true
                FROM ingestion.position_observation AS position JOIN changed_roles USING (position_kind)
                WHERE claim.observation_id = position.observation_id AND NOT claim.pending
                RETURNING claim.observation_id
            )
            SELECT EXISTS (SELECT FROM queued)
                OR EXISTS (SELECT FROM knowledge.dated_appointment_claim WHERE pending)
                OR EXISTS (SELECT FROM knowledge.nominal_candidate_budget_recheck)
            """, transaction: transaction, cancellationToken: token));
        var nominalAffected = false;
        if (nominalRecheckPending)
        {
            await NominalDecisionProjection.BeginAsync(connection, transaction, token);
            nominalAffected = await NominalIdentityResolution.ResolveAsync(connection, transaction, token);
        }
        if (pending)
        {
            await ProviderIdentityProjection.RefreshHatvpParliamentAsync(connection, transaction,
                CanonicalHatvpParliamentIdentity.Source, token);
            await GovernmentIdentityProjection.ResolveAsync(connection, transaction, token);
            await SenateBiographyIdentityProjection.RefreshAsync(connection, transaction, SenatConnector.Source, token);
            await LobbyingDocumentaryIdentityProjection.RefreshAsync(connection, transaction, token);
            await NamedDocumentCitationRule.RefreshAsync(connection, transaction, null, token);
        }
        else if (nominalAffected)
        {
            await GovernmentIdentityProjection.RecheckNominalChangesAsync(connection, transaction, token);
            await LobbyingDocumentaryIdentityProjection.RefreshSourceChangesAsync(connection, transaction, [],
                upstreamChanged: true, token);
        }
        await OfficialHolderIdentityProjection.RefreshAsync(connection, transaction, source: null, token);
        await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token);
        await DatedPositionFacts.RefreshPendingAsync(connection, transaction, token);
        if (pending)
            await CabinetPositionCorroboration.RefreshAsync(connection, transaction, null, token);
        else
            await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, token);
        await transaction.CommitAsync(token);
    }

    internal async Task<bool> RecheckStoredNominalEvidenceAsync(CancellationToken stoppingToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        operation.CancelAfter(TimeSpan.FromSeconds(20));
        var token = operation.Token;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(IdentityResolution.TryLock,
                transaction: transaction, cancellationToken: token)))
            return false;

        var due = (await connection.QueryAsync<PendingNominalEvidenceRecheck>(new CommandDefinition("""
            SELECT claimant_id AS ClaimantId, attempts AS Attempts
            FROM knowledge.nominal_evidence_recheck
            WHERE completed_at IS NULL AND failed_at IS NULL AND next_attempt_at <= statement_timestamp()
            ORDER BY next_attempt_at, claimant_id
            LIMIT @NominalEvidenceRecheckBatchSize
            FOR UPDATE
            """, new { NominalEvidenceRecheckBatchSize }, transaction, cancellationToken: token))).AsList();
        if (due.Count == 0 || await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                NominalPublicationPending, transaction: transaction, cancellationToken: token)))
            return false;

        // Isolate retried claimants so one failing scope cannot exhaust its peers' attempts.
        Guid[] claimants = due[0].Attempts == 0
            ? due.TakeWhile(item => item.Attempts == 0).Select(item => item.ClaimantId).ToArray()
            : [due[0].ClaimantId];
        await transaction.SaveAsync(NominalEvidenceSavepoint, token);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT set_config('demotrack.fact_origin', 'startup_recheck', true);",
                transaction: transaction, cancellationToken: token));
            await NominalDecisionProjection.BeginAsync(connection, transaction, token);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO pg_temp.nominal_changed_claimant (id) SELECT unnest(@claimants)
                """, new { claimants }, transaction, cancellationToken: token));
            var decisionsChanged = await NominalIdentityResolution.RecheckAsync(connection, transaction, token);
            if (decisionsChanged)
            {
                if (await DocumentaryPublicationPendingAsync(connection, transaction, token))
                    return false;

                await GovernmentIdentityProjection.RecheckNominalChangesAsync(connection, transaction, token);
                await LobbyingDocumentaryIdentityProjection.RefreshSourceChangesAsync(connection, transaction, [],
                    upstreamChanged: true, token);
                await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token);
                await DatedPositionFacts.RefreshPendingAsync(connection, transaction, token);
                await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, token);
            }

            // Acceptance can advance during a read committed transaction. Discard work that may have seen a publication gap.
            if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(NominalPublicationPending,
                    transaction: transaction, cancellationToken: token))
                || (decisionsChanged && await DocumentaryPublicationPendingAsync(connection, transaction, token)))
                return false;

            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE knowledge.nominal_evidence_recheck
                SET attempts = attempts + 1, completed_at = statement_timestamp()
                WHERE claimant_id = ANY(@claimants)
                """, new { claimants }, transaction, cancellationToken: token));
        }
        catch (Exception error) when (!stoppingToken.IsCancellationRequested)
        {
            await transaction.RollbackAsync(NominalEvidenceSavepoint, stoppingToken);
            var failed = await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
                WITH attempted AS (
                    UPDATE knowledge.nominal_evidence_recheck
                    SET attempts = attempts + 1,
                        next_attempt_at = CASE attempts
                            WHEN 0 THEN statement_timestamp() + interval '1 minute'
                            WHEN 1 THEN statement_timestamp() + interval '5 minutes'
                            ELSE next_attempt_at
                        END,
                        failed_at = CASE WHEN attempts + 1 = 3 THEN statement_timestamp() END
                    WHERE claimant_id = ANY(@claimants)
                    RETURNING failed_at
                )
                SELECT count(*)::int FROM attempted WHERE failed_at IS NOT NULL
                """, new { claimants }, transaction, cancellationToken: stoppingToken));
            await transaction.CommitAsync(stoppingToken);
            var failure = error is PostgresException postgres ? postgres.SqlState : error.GetType().Name;
            logger.LogWarning("Réexamen des preuves nominatives interrompu ({Failure}). {Retrying} à reprendre, {Failed} en échec définitif.",
                failure, claimants.Length - failed, failed);
            return true;
        }

        await transaction.CommitAsync(stoppingToken);
        return true;
    }

    private sealed record PendingNominalEvidenceRecheck(Guid ClaimantId, int Attempts);

    internal async Task<bool> RecheckNamedDocumentCitationAsync(CancellationToken stoppingToken)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        operation.CancelAfter(TimeSpan.FromSeconds(20));
        var token = operation.Token;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(IdentityResolution.TryLock,
                transaction: transaction, cancellationToken: token)))
            return false;

        // Link writers take the publication lock before adding requests.
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT pg_try_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0));",
                transaction: transaction, cancellationToken: token)))
            return false;

        var request = await connection.QuerySingleOrDefaultAsync<PendingCitationRecheck>(new CommandDefinition("""
            SELECT scope, changed_peers AS ChangedPeers
            FROM knowledge.named_document_citation_recheck
            WHERE failed_at IS NULL AND next_attempt_at <= statement_timestamp()
            ORDER BY next_attempt_at, scope
            LIMIT 1 FOR UPDATE
            """, transaction: transaction, cancellationToken: token));
        if (request is null)
            return false;

        await transaction.SaveAsync(CitationRecheckSavepoint, token);
        try
        {
            var people = (await connection.QueryAsync<Guid>(new CommandDefinition(CitationRecheckPeople, request,
                transaction, cancellationToken: token))).ToArray();
            var inputs = new { request.Scope, people };

            // Acceptance locks the source before the resolver. NOWAIT prevents an inversion
            // and keeps the accepted editions stable throughout the evaluation.
            await connection.ExecuteAsync(new CommandDefinition("""
                SELECT source.key FROM ingestion.source AS source
                WHERE source.key IN ('ethics', 'hatvp-mobility-opinions')
                   OR source.key IN (SELECT person.source FROM knowledge.identity AS person WHERE person.id = ANY(@people))
                ORDER BY source.key FOR SHARE NOWAIT
                """, inputs, transaction, cancellationToken: token));

            if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(CitationPublicationPending, inputs,
                    transaction, cancellationToken: token)))
            {
                await DeferCitationRecheckAsync(connection, transaction, request, token);
            }
            else
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    DELETE FROM knowledge.named_document_citation_recheck WHERE scope = @Scope;
                    SELECT set_config('demotrack.fact_origin', 'startup_recheck', true);
                    """, request, transaction, cancellationToken: token));
                await NamedDocumentCitationRule.RefreshAsync(connection, transaction, [request.Scope], token);
                await OfficialPositionAffiliationRule.RefreshPendingAsync(connection, transaction, token);
                await DatedPositionFacts.RefreshPendingAsync(connection, transaction, token);
                await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, token);
            }
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable
                                              && !stoppingToken.IsCancellationRequested)
        {
            await transaction.RollbackAsync(CitationRecheckSavepoint, stoppingToken);
            await DeferCitationRecheckAsync(connection, transaction, request, stoppingToken);
        }
        catch (Exception error) when (!stoppingToken.IsCancellationRequested)
        {
            await transaction.RollbackAsync(CitationRecheckSavepoint, stoppingToken);
            var terminal = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                UPDATE knowledge.named_document_citation_recheck
                SET attempts = attempts + 1,
                    next_attempt_at = statement_timestamp() + CASE attempts
                        WHEN 0 THEN interval '1 minute' ELSE interval '5 minutes'
                    END,
                    failed_at = CASE WHEN attempts + 1 = 3 THEN statement_timestamp() END
                WHERE scope = @Scope
                RETURNING failed_at IS NOT NULL
                """, request, transaction, cancellationToken: stoppingToken));
            var failure = error is PostgresException postgres ? postgres.SqlState : error.GetType().Name;
            logger.LogWarning("Réexamen d’une citation d’avis interrompu ({Failure}). Échec définitif {Terminal}.",
                failure, terminal);
        }

        await transaction.CommitAsync(stoppingToken);
        return true;
    }

    private static Task DeferCitationRecheckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PendingCitationRecheck request, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition("""
        UPDATE knowledge.named_document_citation_recheck
        SET next_attempt_at = statement_timestamp() + interval '30 seconds'
        WHERE scope = @Scope
        """, request, transaction, cancellationToken: token));

    private sealed class PendingCitationRecheck
    {
        public string Scope { get; set; } = "";
        public Guid[] ChangedPeers { get; set; } = [];
    }

    internal async Task<bool> RunRegistryFollowupAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(IdentityResolution.TryLock,
                transaction: transaction, cancellationToken: token)))
            return false;

        var request = await connection.QuerySingleOrDefaultAsync<PendingRegistryFollowup>(new CommandDefinition("""
            SELECT job.kind, job.other_inputs_changed AS OtherInputsChanged,
                   event.event_id AS EventId, event.import_id AS ImportId, event.source, event.revision,
                   event.contract_version AS ContractVersion
            FROM knowledge.registry_followup AS job
            JOIN events.event_journal AS event ON event.event_id = job.event_id
            JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (event.source, event.revision)
            JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (event.source, event.revision)
            WHERE job.failed_at IS NULL AND job.next_attempt_at <= statement_timestamp()
            ORDER BY job.kind DESC
            LIMIT 1 FOR UPDATE OF job
            """, transaction: transaction, cancellationToken: token));
        if (request is null)
            return false;

        await transaction.SaveAsync(RegistryFollowupSavepoint, token);
        try
        {
            if (request.Kind == "directory")
            {
                var message = new ObservationBatchAccepted(request.EventId, request.ImportId, request.Source,
                    request.Revision, request.ContractVersion);
                await EnrichmentAdmission.QueueAsync(connection, transaction, message, 0, [], token);
                if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                        SELECT EXISTS (SELECT FROM ingestion.source WHERE (key, revision) = (@Source, @Revision))
                        """, request, transaction, cancellationToken: token)))
                    return false;
            }
            else if (!await LobbyingDocumentaryIdentityProjection.RecheckRegistryAsync(connection, transaction,
                         request.EventId, request.OtherInputsChanged, token))
                return false;

            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM knowledge.registry_followup WHERE (kind, event_id) = (@Kind, @EventId)
                """, request, transaction, cancellationToken: token));
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            await transaction.RollbackAsync(RegistryFollowupSavepoint, token);
            var terminal = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                UPDATE knowledge.registry_followup
                SET attempts = attempts + 1,
                    next_attempt_at = CASE attempts
                        WHEN 0 THEN statement_timestamp() + interval '1 minute'
                        WHEN 1 THEN statement_timestamp() + interval '5 minutes'
                        ELSE next_attempt_at
                    END,
                    failed_at = CASE WHEN attempts + 1 = 3 THEN statement_timestamp() END
                WHERE (kind, event_id) = (@Kind, @EventId)
                RETURNING failed_at IS NOT NULL
                """, request, transaction, cancellationToken: token));

            var failure = error is PostgresException postgres ? postgres.SqlState : error.GetType().Name;
            logger.LogWarning("Suivi du registre {Kind} interrompu ({Failure}). Échec définitif {Terminal}.",
                request.Kind, failure, terminal);
        }
        await transaction.CommitAsync(token);
        return true;
    }

    private sealed record PendingRegistryFollowup(string Kind, bool OtherInputsChanged,
        Guid EventId, Guid ImportId, string Source, long Revision, int ContractVersion);

    private static async Task<bool> DocumentaryPublicationPendingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var sources = (await connection.QueryAsync<string>(new CommandDefinition(
            PendingPublications + "SELECT DISTINCT source FROM pending",
            transaction: transaction, cancellationToken: token))).ToArray();
        return sources.Length != 0 && await LobbyingDocumentaryIdentityProjection.DependsOnSourcesAsync(
            connection, transaction, sources, token);
    }

    private const string PendingPublications = """
        WITH pending AS (
            SELECT accepted.id, accepted.source, accepted.publication_scope
            FROM ingestion.source AS source
            LEFT JOIN knowledge.source_projection AS projected ON projected.source = source.key
            JOIN ingestion.batch AS accepted ON accepted.source = source.key AND accepted.publication_scope = ''
                AND accepted.revision > coalesce(projected.revision, 0) AND accepted.revision <= source.revision
            UNION ALL
            SELECT accepted.id, accepted.source, accepted.publication_scope
            FROM ingestion.source_scope AS scope
            LEFT JOIN knowledge.scope_projection AS projected USING (source, scope)
            JOIN ingestion.batch AS accepted ON (accepted.source, accepted.publication_scope, accepted.revision) =
                (scope.source, scope.scope, scope.revision)
            WHERE scope.revision > coalesce(projected.revision, 0)
        )
        """;

    private const string CitationRecheckPeople = """
        WITH RECURSIVE stored(id) AS (
            SELECT id FROM knowledge.identity
            WHERE (source, kind, source_entity_id) =
                ('hatvp-mobility-opinions', 'person', 'hatvp-mobility-opinions:' || @Scope || ':subject')
            UNION
            SELECT CASE WHEN decision.claimant_id = stored.id THEN decision.subject_id ELSE decision.claimant_id END
            FROM stored
            JOIN knowledge.identity_candidate AS decision ON stored.id IN (decision.claimant_id, decision.subject_id)
            WHERE (decision.method, decision.rule_version) = ('named_document_citation', 1)
              AND decision.state <> 'superseded'
        ), subjects AS (
            SELECT id FROM stored
            UNION
            -- Candidates can share competitors even when one has no stored decision yet.
            SELECT opinion.entity_id FROM read_model.projected_identity AS opinion
            JOIN read_model.projected_identity AS subject USING (normalized_name)
            JOIN stored ON subject.entity_id = stored.id
            WHERE (opinion.source, opinion.kind) = ('hatvp-mobility-opinions', 'person')
              AND opinion.normalized_name <> ''
        )
        SELECT id FROM subjects
        UNION SELECT unnest(@ChangedPeers::uuid[])
        UNION
        SELECT CASE WHEN link.canonical_id = subjects.id THEN link.alias_id ELSE link.canonical_id END
        FROM subjects
        JOIN knowledge.identity_publication_link AS link ON subjects.id IN (link.canonical_id, link.alias_id)
        WHERE link.method <> 'named_document_citation'
        """;

    private const string CitationPublicationPending = PendingPublications + """
        , people AS (
            SELECT person.* FROM knowledge.identity AS person WHERE person.id = ANY(@people)
        )
        SELECT EXISTS (
            SELECT FROM pending
            WHERE (pending.source, pending.publication_scope) IN (('ethics', ''), ('hatvp-mobility-opinions', @Scope))
               OR (pending.publication_scope = '' AND pending.source IN (SELECT source FROM people))
               OR EXISTS (
                   -- Include the scope's last published subject when the replacement removes it.
                   SELECT FROM people
                   JOIN knowledge.identity_evidence AS binding ON binding.entity_id = people.id
                   JOIN ingestion.observation AS observed ON observed.id = binding.observation_id
                   JOIN ingestion.batch AS origin ON origin.id = observed.batch_id
                   JOIN knowledge.scope_projection AS published
                     ON (published.source, published.scope, published.revision) =
                        (origin.source, origin.publication_scope, origin.revision)
                   WHERE (origin.source, origin.publication_scope) = (pending.source, pending.publication_scope)
               ) OR EXISTS (
                   SELECT FROM ingestion.person_observation AS incoming
                   JOIN people ON (people.source, people.source_entity_id) = (pending.source, incoming.source_entity_id)
                   WHERE incoming.batch_id = pending.id
               ) OR (pending.source = 'hatvp-mobility-opinions' AND EXISTS (
                   -- A new unprojected opinion can compete with the same endpoints.
                   SELECT FROM ingestion.person_observation AS incoming
                   JOIN read_model.projected_identity AS opinion USING (normalized_name)
                   JOIN people ON people.id = opinion.entity_id
                   WHERE (opinion.source, opinion.kind) = ('hatvp-mobility-opinions', 'person')
                     AND incoming.normalized_name <> '' AND incoming.batch_id = pending.id
                     AND incoming.source_entity_id = pending.source || ':' || pending.publication_scope || ':subject'
               ))
        )
        """;

    private const string NominalPublicationPending = PendingPublications + """
        SELECT EXISTS (
            SELECT FROM pending
            WHERE EXISTS (
                SELECT FROM ingestion.nominal_decision_observation AS act WHERE act.batch_id = pending.id
            ) OR EXISTS (
                -- Sibling scopes can supply the public representatives of a claim's participants.
                SELECT FROM knowledge.identity_reference_claim WHERE source = pending.source AND rule_version = 2
                UNION ALL
                SELECT FROM knowledge.dated_appointment_claim WHERE source = pending.source
            ) OR (pending.source = 'ethics' AND EXISTS (
                -- Mobility proofs require the accepted catalogue revision to be projected.
                SELECT FROM knowledge.dated_appointment_claim WHERE source = 'hatvp-mobility-opinions'
                UNION ALL
                SELECT FROM knowledge.identity_reference_claim
                WHERE source = 'hatvp-mobility-opinions' AND rule_version = 2
            )) OR EXISTS (
                -- An increment can affect proof from another article of an already projected text.
                SELECT FROM read_model.projected_nominal_decision AS act
                JOIN ingestion.batch AS proof ON (proof.source, proof.revision) = (act.source, act.revision)
                WHERE (act.source, proof.publication_scope) = (pending.source, pending.publication_scope)
            )
        )
        """;

    public async Task<IntegrityReport> CheckIntegrityAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.quality");
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY; SET LOCAL jit = off", transaction: transaction,
            cancellationToken: token));
        var collectionCooldownRoutes = EnrichmentQueue.CollectionCooldownRoutes.ToArray();
        using var results = await connection.QueryMultipleAsync(new CommandDefinition("""
            WITH readable_proofs AS MATERIALIZED (
                SELECT id FROM ingestion.public_observation WHERE kind IN ('relationship', 'nominal_decision')
            ), unproved_relationships AS MATERIALIZED (
                SELECT observation_id FROM read_model.projected_relationship AS edge
                WHERE NOT EXISTS (SELECT FROM readable_proofs AS proof WHERE proof.id = edge.observation_id)
            ), unproved_decisions AS MATERIALIZED (
                SELECT observation_id FROM read_model.projected_nominal_decision AS decision
                WHERE NOT EXISTS (SELECT FROM readable_proofs AS proof WHERE proof.id = decision.observation_id)
            )
            SELECT clock_timestamp() AS CheckedAt,
                   (SELECT count(*) FROM unproved_relationships AS edge
                    JOIN LATERAL (
                        SELECT 1 FROM read_model.relationship WHERE observation_id = edge.observation_id LIMIT 1
                    ) AS visible ON true) AS ReadableRelationshipsWithoutProof,
                   (SELECT count(*) FROM unproved_decisions AS decision
                    JOIN LATERAL (
                        SELECT 1 FROM read_model.nominal_decision WHERE observation_id = decision.observation_id LIMIT 1
                    ) AS visible ON true) AS ReadableDecisionsWithoutProof,
                   (SELECT count(*) FROM events.event_journal AS event
                    WHERE event.event_type = @EventType AND NOT EXISTS (
                        SELECT FROM events.outbox AS envelope WHERE envelope.event_id = event.event_id
                    )) AS ImportsWithoutOutbox,
                   (SELECT count(*) FROM events.outbox AS envelope
                    JOIN events.event_journal AS event ON event.event_id = envelope.event_id
                    WHERE envelope.status = 'published' AND event.event_type = @EventType AND NOT EXISTS (
                        SELECT FROM events.consumer_receipts AS receipt
                        WHERE receipt.event_id = envelope.event_id AND receipt.consumer_name = @ConsumerName
                    )) AS PublishedImportsAwaitingReceipt,
                   (SELECT count(*) FROM knowledge.identity_candidate WHERE state = 'ambiguous') AS AmbiguousIdentityCandidates,
                   (SELECT count(*) FROM knowledge.identity_candidate WHERE state = 'contradicted') AS ContradictedIdentityCandidates,
                   (SELECT count(*) FROM knowledge.position_fact_evidence) AS PositionFactEvidence,
                   (SELECT count(*) FROM knowledge.government_identity_recheck) AS PendingGovernmentIdentityRechecks,
                   (SELECT count(*)
                    FROM knowledge.position_appointment_evidence_candidate AS expected
                    FULL JOIN knowledge.position_fact_evidence AS actual
                      USING (position_observation_id, supporting_observation_id, kind)
                    WHERE (expected.effective_on, expected.identity_rule_version, expected.identity_method) IS DISTINCT FROM
                          (actual.effective_on, actual.identity_rule_version, actual.identity_method)) AS PositionFactEvidenceDrift;

            SELECT method, rule_version AS RuleVersion, state, count(*) AS Count
            FROM knowledge.identity_candidate
            GROUP BY method, rule_version, state
            ORDER BY method, rule_version, state;

            SELECT method, origin, triggering_source AS TriggeringSource,
                   triggering_batch_origin AS TriggeringBatchOrigin, count(*) AS Count,
                   count(*) FILTER (WHERE has_operator_input) AS CountWithOperatorInput,
                   count(*) FILTER (WHERE has_unknown_input_origin) AS CountWithUnknownInputOrigin,
                   count(*) FILTER (WHERE has_unknown_supporting_origin) AS CountWithUnknownSupportingOrigin,
                   count(*) FILTER (WHERE EXISTS (
                       SELECT FROM knowledge.identity_resolution_dependency AS dependency
                       WHERE dependency.transition_id = provenance.transition_id
                   )) AS CountWithRecordedIdentityDependencies,
                   count(*) FILTER (WHERE automatic_trigger) AS CountWithAutomaticTrigger,
                   count(*) FILTER (WHERE proof_collection_origin = 'scheduled_collection') AS CountFromScheduledProofCollection,
                   count(*) FILTER (WHERE proof_collection_origin = 'manual_import') AS CountFromManualProofCollection,
                   count(*) FILTER (WHERE discovery_origin = 'documented_automatic') AS CountDocumentedAutomatic,
                   count(*) FILTER (WHERE discovery_origin = 'operator_assisted') AS CountWithOperatorInvolvement,
                   count(*) FILTER (WHERE discovery_origin = 'reassessment') AS CountDuringReassessment,
                   count(*) FILTER (WHERE discovery_origin = 'undetermined') AS CountWithUndeterminedDiscoveryOrigin
            FROM knowledge.identity_first_confirmation_provenance AS provenance
            GROUP BY method, origin, triggering_source, triggering_batch_origin
            ORDER BY method, origin, triggering_source, triggering_batch_origin;

            SELECT method, rule_version AS RuleVersion, reason, count AS Count
            FROM read_model.identity_decision_proof_gaps()
            ORDER BY method, rule_version, reason;

            SELECT method, rule_version AS RuleVersion, reason, candidate_budget AS CandidateBudget, count(*) AS Count
            FROM knowledge.identity_resolution_deferral
            WHERE closed_at IS NULL
            GROUP BY method, rule_version, reason, candidate_budget
            ORDER BY method, rule_version, reason, candidate_budget;

            SELECT method, rule_version AS RuleVersion, evidence_basis AS EvidenceBasis, reason, count(*) AS Count
            FROM knowledge.identity_evidence_rejection
            WHERE closed_at IS NULL
            GROUP BY method, rule_version, evidence_basis, reason
            ORDER BY method, rule_version, evidence_basis, reason;

            SELECT fact_kind AS FactKind, change_kind AS ChangeKind, count(*) AS Count
            FROM events.reconciled_fact_transition
            GROUP BY fact_kind, change_kind
            ORDER BY fact_kind, change_kind;

            SELECT request.kind, coalesce(request.outcome, 'pending') AS Outcome, count(*) AS Count,
                   count(*) FILTER (WHERE request.lease_expires_at > statement_timestamp()) AS Leased,
                   count(*) FILTER (WHERE ready.due) AS Due,
                   count(*) FILTER (WHERE request.next_attempt_at IS NULL) AS WithoutScheduledRetry,
                   min(request.next_attempt_at) FILTER (WHERE ready.due) AS OldestDueAt,
                   max(provider.blocked_until) FILTER (WHERE provider.blocked_until > statement_timestamp()) AS ProviderBlockedUntil
            FROM knowledge.enrichment_request AS request
            LEFT JOIN unnest(@CollectionCooldownKinds::text[], @CollectionCooldownProviders::text[]) AS route(kind, provider)
                ON route.kind = request.kind
            LEFT JOIN knowledge.enrichment_provider_cooldown AS enrichment_cooldown
                ON enrichment_cooldown.provider = coalesce(route.provider, request.kind)
            LEFT JOIN ingestion.collection_provider AS collection_cooldown ON collection_cooldown.provider = route.provider
            CROSS JOIN LATERAL (VALUES (greatest(enrichment_cooldown.blocked_until, collection_cooldown.blocked_until)))
                AS provider(blocked_until)
            CROSS JOIN LATERAL (VALUES (request.next_attempt_at <= statement_timestamp()
                AND (request.lease_expires_at IS NULL OR request.lease_expires_at <= statement_timestamp()))) AS ready(due)
            GROUP BY request.kind, request.outcome
            ORDER BY request.kind, request.outcome NULLS FIRST;

            SELECT count(*) AS Total,
                   count(*) FILTER (WHERE completed_at IS NOT NULL) AS Completed,
                   count(*) FILTER (WHERE completed_at IS NULL AND failed_at IS NULL) AS Pending,
                   count(*) FILTER (WHERE failed_at IS NOT NULL) AS Failed,
                   count(*) FILTER (WHERE completed_at IS NULL AND failed_at IS NULL AND attempts > 0) AS Retrying
            FROM knowledge.nominal_evidence_recheck;

            SELECT count(*) FILTER (WHERE failed_at IS NULL) AS Pending,
                   count(*) FILTER (WHERE failed_at IS NOT NULL) AS Failed,
                   count(*) FILTER (WHERE failed_at IS NULL AND attempts > 0) AS Retrying,
                   min(next_attempt_at) FILTER (WHERE failed_at IS NULL AND next_attempt_at <= statement_timestamp()) AS OldestDueAt
            FROM knowledge.named_document_citation_recheck;
            """, new
            {
                ObservationBatchAccepted.EventType, IdentityProjection.ConsumerName,
                CollectionCooldownKinds = collectionCooldownRoutes.Select(route => route.Key).ToArray(),
                CollectionCooldownProviders = collectionCooldownRoutes.Select(route => route.Value).ToArray()
            }, transaction,
            commandTimeout: 45, cancellationToken: token));
        var report = await results.ReadSingleAsync<IntegrityReport>();
        var decisionCounts = (await results.ReadAsync<IdentityDecisionCount>()).AsList();
        var firstConfirmations = (await results.ReadAsync<IdentityFirstConfirmationCount>()).AsList();
        var proofGaps = (await results.ReadAsync<IdentityProofGapCount>()).AsList();
        var deferrals = (await results.ReadAsync<IdentityDeferralCount>()).AsList();
        var rejections = (await results.ReadAsync<IdentityEvidenceRejectionCount>()).AsList();
        var factTransitions = (await results.ReadAsync<FactTransitionCount>()).AsList();
        var enrichment = (await results.ReadAsync<EnrichmentOutcomeCount>()).AsList();
        var nominalEvidenceRechecks = await results.ReadSingleAsync<NominalEvidenceRecheckCounts>();
        var namedDocumentCitationRechecks = await results.ReadSingleAsync<NamedDocumentCitationRecheckCounts>();

        var corpus = await connection.QuerySingleAsync<CorpusCounts>(new CommandDefinition("""
            WITH public_identities AS MATERIALIZED (
                SELECT entity_id, source FROM read_model.identity
            ), potential_aliases AS (
                SELECT DISTINCT alias_id FROM knowledge.identity_link_candidate_endpoints
            ), resolved_aliases AS MATERIALIZED (
                SELECT member.entity_id, resolved.entity_id AS anchor_id
                FROM potential_aliases AS candidate
                JOIN public_identities AS member ON member.entity_id = candidate.alias_id
                CROSS JOIN LATERAL read_model.resolve_graph_node(member.entity_id) AS resolved
            ), canonical_sources AS (
                SELECT count(DISTINCT member.source) AS source_count
                FROM public_identities AS member
                LEFT JOIN resolved_aliases AS alias USING (entity_id)
                GROUP BY coalesce(alias.anchor_id, member.entity_id)
            ), reconciled_positions AS (
                SELECT DISTINCT position_observation_id
                FROM knowledge.position_fact_evidence
                WHERE kind = 'appointment'
            )
            SELECT (SELECT count(*) FROM ingestion.observation) AS StoredObservationRowsAllEditions,
                   (SELECT count(*) FROM ingestion.person_observation) AS StoredPersonObservationRowsAllEditions,
                   (SELECT count(*) FROM ingestion.nominal_decision_observation) AS StoredNominalDecisionObservationRowsAllEditions,
                   (SELECT count(*) FROM public_identities) AS PublicSourceIdentities,
                   count(*) AS PublicCanonicalIdentities,
                   count(*) FILTER (WHERE source_count = 1) AS PublicSingleSourceCanonicalIdentities,
                   count(*) FILTER (WHERE source_count > 1) AS PublicMultisourceCanonicalIdentities,
                   (SELECT count(*) FROM reconciled_positions AS position
                    WHERE EXISTS (
                        SELECT FROM read_model.position_fact_evidence_at(position.position_observation_id) AS proof
                        WHERE proof.kind = 'appointment'
                    )) AS PositionsWithCurrentPublicReconciledNominationEvidence
            FROM canonical_sources;
            """, transaction: transaction, commandTimeout: 120, cancellationToken: token));
        await transaction.CommitAsync(token);
        return report with
        {
            IdentityDecisions = decisionCounts, IdentityFirstConfirmations = firstConfirmations, IdentityProofGaps = proofGaps,
            IdentityDeferrals = deferrals, IdentityEvidenceRejections = rejections, FactTransitions = factTransitions,
            Enrichment = enrichment, NominalEvidenceRechecks = nominalEvidenceRechecks,
            NamedDocumentCitationRechecks = namedDocumentCitationRechecks, Corpus = corpus
        };
    }

    public async Task<IReadOnlyList<DocumentaryReviewCount>> DocumentaryReviewStatusAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return (await connection.QueryAsync<DocumentaryReviewCount>(new CommandDefinition("""
            SELECT source, kind, count(*) AS Count
            FROM ingestion.current_documentary_review
            GROUP BY source, kind
            ORDER BY source, kind
            """, commandTimeout: 10, cancellationToken: token))).AsList();
    }

    public async Task<IReadOnlyList<RegistryFollowupStatus>> RegistryFollowupsStatusAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return (await connection.QueryAsync<RegistryFollowupStatus>(new CommandDefinition("""
            SELECT request.kind, event.revision, request.attempts, request.next_attempt_at AS NextAttemptAt,
                   request.failed_at AS FailedAt
            FROM knowledge.registry_followup AS request
            JOIN events.event_journal AS event ON event.event_id = request.event_id
            ORDER BY request.kind
            """, commandTimeout: 10, cancellationToken: token))).AsList();
    }

    public sealed record RegistryFollowupStatus(string Kind, long Revision, int Attempts, DateTime NextAttemptAt, DateTime? FailedAt);

    public async Task<bool> RetryRegistryFollowupAsync(string kind, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.registry_followup AS job
            SET attempts = 0, next_attempt_at = statement_timestamp(), failed_at = NULL
            FROM events.event_journal AS event
            JOIN ingestion.source AS accepted ON (accepted.key, accepted.revision) = (event.source, event.revision)
            JOIN knowledge.source_projection AS published ON (published.source, published.revision) = (event.source, event.revision)
            WHERE job.kind = @kind AND job.event_id = event.event_id AND job.failed_at IS NOT NULL
            """, new { kind }, cancellationToken: token)) == 1;
    }

    public async Task<bool> RebuildAsync(string source, CancellationToken cancellationToken)
    {
        if (source == CanonicalHatvpParliamentIdentity.Source)
            return await projection.PublishHatvpParliamentChecksAsync(null, cancellationToken, rebuild: true);

        List<ObservationBatchAccepted> messages;
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            messages = (await connection.QueryAsync<ObservationBatchAccepted>(new CommandDefinition(
                """
                SELECT DISTINCT ON (batch.publication_scope)
                       event.event_id AS EventId, event.import_id AS ImportId, event.source, event.revision,
                       event.contract_version AS ContractVersion
                FROM events.event_journal AS event
                JOIN ingestion.batch AS batch ON batch.id = event.import_id
                JOIN knowledge.batch_publication AS published ON published.batch_id = batch.id
                WHERE event.source = @source AND event.event_type = 'observation_batch_accepted'
                ORDER BY batch.publication_scope, event.revision DESC
                """, new { source }, cancellationToken: cancellationToken))).AsList();
        }

        foreach (var message in messages)
            await projection.ProjectAsync(message, cancellationToken, rebuild: true);
        if (messages.Count == 0)
            return false;

        await using var facts = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await facts.BeginTransactionAsync(cancellationToken);
        await facts.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock +
            "SELECT set_config('demotrack.fact_origin', 'rebuild_repair', true);", transaction: transaction,
            cancellationToken: cancellationToken));
        await facts.ExecuteAsync(new CommandDefinition("""
            SELECT knowledge.reconcile_position_appointment_evidence(ARRAY(
                SELECT DISTINCT decision.claim_observation_id
                FROM knowledge.identity_candidate AS decision
                JOIN ingestion.position_observation AS position ON position.observation_id = decision.claim_observation_id
                JOIN ingestion.nominal_decision_observation AS appointment ON appointment.observation_id = decision.decision_observation_id
                JOIN ingestion.batch AS position_batch ON position_batch.id = position.batch_id
                JOIN ingestion.batch AS appointment_batch ON appointment_batch.id = appointment.batch_id
                WHERE (decision.method, decision.rule_version) = ('nominal_document', 2)
                  AND (position_batch.source = @source OR appointment_batch.source = @source)
            ));
            """, new { source }, transaction, cancellationToken: cancellationToken));
        await CabinetPositionCorroboration.RefreshSourceAsync(facts, transaction, source, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task WithdrawAsync(string source, string scope, string key, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var withdrawalIsIndependent = source is AssembleeVotes.Source or SenatVotes.Source or DecpConnector.Source
            or EntrepriseConnector.Source or CanonicalBodaccMandates.Source
            or AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource;
        // A withdrawal must observe any projection already in flight for this source.
        // Independent withdrawals only need to prevent a source publication from advancing.
        var sourceLock = withdrawalIsIndependent ? " FOR SHARE" : " FOR UPDATE";
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.source (key) VALUES (@source) ON CONFLICT DO NOTHING;
            SELECT revision FROM ingestion.source WHERE key = @source
            """ + sourceLock, new { source }, transaction, cancellationToken: cancellationToken));
        if (source == HatvpConnector.Source)
            await GovernmentIdentityProjection.CaptureHatvpWithdrawalAsync(connection, transaction, scope, key, cancellationToken);

        string[] withdrawalKeys = source == BercyBiographyConnector.Source && scope == "document"
            ? await BercyWithdrawalKeysAsync(connection, transaction, key, cancellationToken)
            : [key];
        var inserted = await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @source, @scope, external_id FROM unnest(@withdrawalKeys::text[]) AS withdrawn(external_id)
            ON CONFLICT DO NOTHING
            """, new { source, scope, withdrawalKeys }, transaction, cancellationToken: cancellationToken));
        var upstreamIdentityChanged = false;
        if (source == CanonicalBodaccMandates.Source && scope == "observation")
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id)
                SELECT 'bodacc', 'document', notice.parts[1]
                FROM regexp_match(@key, '^bodacc:([ABC][0-9]{9,}):[0-9a-f]{64}$') AS notice(parts)
                ON CONFLICT DO NOTHING
                """, new { key }, transaction, cancellationToken: cancellationToken));
        }
        if (source == AmendmentsConnector.SenatSource)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id)
                SELECT source, 'observation', amendment_key
                FROM ingestion.parliament_amendment_provider_key
                WHERE source = @source AND provider_id = @key
                ON CONFLICT DO NOTHING
                """, new { source, key }, transaction, cancellationToken: cancellationToken));
        }
        if (inserted > 0 && (scope != "observation" || withdrawalIsIndependent))
            await RefreshScopedIdentityWithdrawalsAsync(connection, transaction, source, cancellationToken);
        if (source == SenatAgasConnector.Source)
        {
            await CanonicalSenatAgas.WithdrawAsync(connection, transaction, scope, key, cancellationToken);
        }
        else if (DocumentaryReviewStaging.IsSource(source))
        {
            if (source == CadaConnector.Source)
            {
                var stableKey = scope == "observation" ? CanonicalCadaObservations.StableAssertionKey(key) : key;
                await connection.ExecuteAsync(new CommandDefinition(RedactCadaAssertions, new { source, scope, key, stableKey },
                    transaction, cancellationToken: cancellationToken));
            }
        }
        else if (inserted > 0 && !withdrawalIsIndependent)
        {
            if (scope == "observation")
            {
                var withdrawal = source switch
                {
                    EcologieBiographyConnector.Source => WithdrawEcologiePeriods,
                    AssembleeConnector.Source when key.StartsWith("assemblee:collaboration", StringComparison.Ordinal) =>
                        WithdrawAssemblyCollaborations,
                    _ => WithdrawObservationSuccessors
                };
                await connection.ExecuteAsync(new CommandDefinition(withdrawal, new { source, key },
                    transaction, cancellationToken: cancellationToken));
                await RefreshScopedIdentityWithdrawalsAsync(connection, transaction, source, cancellationToken);
            }
            var nominalAffected = await NominalDecisionProjection.RefreshWithdrawalsAsync(
                connection, transaction, source, scope, key, cancellationToken);
            await ExactIdentityResolution.RefreshWithdrawalsAsync(connection, transaction, source, scope, key, cancellationToken);
            await DeclaredParliamentaryEmployment.RefreshWithdrawalAsync(connection, transaction, source, scope, key, cancellationToken);
            var parliamentarySubjects = await ProviderIdentityProjection.RefreshHatvpParliamentWithdrawalAsync(
                connection, transaction, source, scope, key, cancellationToken);
            var government = await GovernmentIdentityProjection.RefreshWithdrawalAsync(
                connection, transaction, source, parliamentarySubjects, cancellationToken);
            if (source == CanonicalHatvpParliamentIdentity.Source)
                await LobbyingDocumentaryIdentityProjection.RefreshParliamentaryProofChangesAsync(connection, transaction,
                    nominalAffected || government.RequiresDependentRecheck, parliamentarySubjects.Length != 0, cancellationToken);
            else
                upstreamIdentityChanged = nominalAffected || parliamentarySubjects.Length != 0 || government.DecisionsChanged;
        }
        else if (inserted > 0 && scope == "observation" && source is AssembleeVotes.Source or SenatVotes.Source)
        {
            var actorSource = source == AssembleeVotes.Source ? AssembleeConnector.Source : SenatConnector.Source;
            var parliamentarySubjects = await ProviderIdentityProjection.RefreshHatvpParliamentAsync(
                connection, transaction, actorSource, cancellationToken);
            upstreamIdentityChanged = parliamentarySubjects.Length != 0;
            if (upstreamIdentityChanged)
                await GovernmentIdentityProjection.RecheckParliamentarySubjectsAsync(
                    connection, transaction, parliamentarySubjects, cancellationToken);
        }
        if (inserted > 0 && withdrawalIsIndependent)
        {
            upstreamIdentityChanged |= await NominalDecisionProjection.RefreshWithdrawalsAsync(
                connection, transaction, source, scope, key, cancellationToken, requireAffectedEvidence: true);
            await ExactIdentityResolution.RefreshWithdrawalsAsync(connection, transaction, source, scope, key, cancellationToken);
        }

        if (inserted > 0)
        {
            await SenateBiographyIdentityProjection.RefreshWithdrawalAsync(connection, transaction, source, scope, cancellationToken);
            if (source != CanonicalHatvpParliamentIdentity.Source)
                await LobbyingDocumentaryIdentityProjection.RefreshSourceChangesAsync(connection, transaction,
                    [source], upstreamIdentityChanged, cancellationToken);
            await OfficialHolderIdentityProjection.RefreshAsync(connection, transaction, source, cancellationToken);
            await OfficialPositionAffiliationRule.RefreshWithdrawalsAsync(connection, transaction, source, scope, key, cancellationToken);
            await AssemblyHearingIdentityProjection.RefreshAsync(connection, transaction, source, null, cancellationToken);
            var opinionScopes = await NamedDocumentCitationRule.RefreshWithdrawalAsync(
                connection, transaction, source, scope, key, cancellationToken);
            await DatedPositionFacts.RefreshWithdrawalAsync(connection, transaction, source, scope, key, cancellationToken);
            if (opinionScopes is not null)
                await CabinetPositionCorroboration.RefreshOpinionScopesAsync(connection, transaction, opinionScopes, cancellationToken);
            else
                await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<string[]> BercyWithdrawalKeysAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string key, CancellationToken token)
    {
        if (key.Length is >= 1 and <= 10 && key[0] != '0' && key.All(char.IsAsciiDigit))
            return [key, "publication:" + BercyBiographyConnector.PublicationKey(key)];
        if (key.Length == 64 && key.All(char.IsAsciiHexDigitLower))
            return [key, "publication:" + key];
        string permalink;
        string[] urls;
        if (key.StartsWith("permalink:", StringComparison.Ordinal) && key.Length == "permalink:".Length + 64 &&
            key["permalink:".Length..].All(char.IsAsciiHexDigitLower))
        {
            permalink = key["permalink:".Length..];
            urls = [];
        }
        else
        {
            if (!Uri.TryCreate(key, UriKind.Absolute, out var url) || url.Host != BercyBiographyConnector.Index.Host)
                return [key];
            permalink = BercyBiographyConnector.PermalinkKey(key);
            var withoutSlash = key.TrimEnd('/');
            urls = [withoutSlash, withoutSlash + "/"];
        }
        // The captured request key and URL retain the notice identity after payload redaction.
        // Prefer the published association when that permalink is registered.
        var publications = (await connection.QueryAsync<string>(new CommandDefinition("""
            WITH registered AS (
                SELECT publication_key FROM ingestion.bercy_publication_permalink WHERE permalink_key = @permalink
            )
            SELECT publication_key FROM registered
            UNION
            SELECT encode(sha256(convert_to(notice.parts[1], 'UTF8')), 'hex')
            FROM ingestion.document AS captured
            CROSS JOIN LATERAL regexp_match(captured.external_id, '^bercy-biographies:notice:([1-9][0-9]{0,9})$') AS notice(parts)
            WHERE (captured.source, captured.version) = (@Source, 'analysis-input:' || @Contract)
              AND (captured.url = ANY (@urls) OR (cardinality(@urls) = 0 AND
                  encode(sha256(convert_to(rtrim(captured.url, '/') || '/', 'UTF8')), 'hex') = @permalink))
              AND NOT EXISTS (SELECT FROM registered)
            LIMIT 2
            """, new { permalink, urls, BercyBiographyConnector.Source, BercyBiographyReading.Contract },
            transaction, cancellationToken: token))).ToArray();

        if (publications.Length > 1)
            throw new InvalidDataException("Plusieurs communiqués de Bercy utilisent ce lien. Indiquez l’identifiant numérique du communiqué à retirer.");
        var permalinkAlias = "permalink:" + permalink;
        string[] keys = publications is [var publicationKey] ? [key, permalinkAlias, "publication:" + publicationKey] : [key, permalinkAlias];
        return keys.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static Task RefreshScopedIdentityWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition("""
        -- Select the scoped representatives before testing visibility by observation ID.
        WITH scoped AS MATERIALIZED (
            SELECT identity.entity_id, identity.observation_id
            FROM read_model.projected_identity AS identity
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (identity.source, identity.revision)
            -- HATVP already holds the resolution lock. Its withdrawals only change HATVP visibility,
            -- so leave representatives locked by other source publications alone.
            WHERE (batch.publication_scope <> '' OR (identity.source = @source AND EXISTS (
                    SELECT FROM knowledge.scope_projection WHERE source = identity.source
                  )))
              AND (@source <> 'hatvp' OR identity.source = @source)
        )
        SELECT read_model.refresh_scoped_identity_representatives(ARRAY(
            SELECT scoped.entity_id FROM scoped
            WHERE NOT EXISTS (SELECT FROM ingestion.public_observation_by_id(scoped.observation_id))
        ));
        """, new { source }, transaction, cancellationToken: token));

    public sealed record DocumentaryReviewCount(string Source, string Kind, long Count);

    public sealed record IdentityDecisionCount(string Method, int RuleVersion, string State, long Count);

    public sealed record IdentityFirstConfirmationCount(string Method, string? Origin, string? TriggeringSource,
        string? TriggeringBatchOrigin, long Count, long CountWithOperatorInput, long CountWithUnknownInputOrigin,
        long CountWithUnknownSupportingOrigin, long CountWithRecordedIdentityDependencies, long CountWithAutomaticTrigger,
        long CountFromScheduledProofCollection, long CountFromManualProofCollection,
        long CountDocumentedAutomatic,
        long CountWithOperatorInvolvement, long CountDuringReassessment, long CountWithUndeterminedDiscoveryOrigin);

    public sealed record IdentityProofGapCount(string Method, int RuleVersion, string Reason, long Count);

    public sealed record EnrichmentOutcomeCount(string Kind, string Outcome, long Count, long Leased, long Due,
        long WithoutScheduledRetry, DateTime? OldestDueAt, DateTime? ProviderBlockedUntil);

    public sealed record NominalEvidenceRecheckCounts(long Total, long Completed, long Pending, long Failed, long Retrying);

    public sealed record NamedDocumentCitationRecheckCounts(long Pending, long Failed, long Retrying, DateTime? OldestDueAt);

    public sealed record IntegrityReport(DateTime CheckedAt, long ReadableRelationshipsWithoutProof,
        long ReadableDecisionsWithoutProof, long ImportsWithoutOutbox,
        long PublishedImportsAwaitingReceipt,
        long AmbiguousIdentityCandidates, long ContradictedIdentityCandidates,
        long PositionFactEvidence, long PendingGovernmentIdentityRechecks, long PositionFactEvidenceDrift)
    {
        public long ConfirmedIdentityDecisionsWithoutCurrentProof => IdentityProofGaps.Sum(gap => gap.Count);
        public IReadOnlyList<IdentityDecisionCount> IdentityDecisions { get; init; } = [];
        public IReadOnlyList<IdentityFirstConfirmationCount> IdentityFirstConfirmations { get; init; } = [];
        public IReadOnlyList<IdentityProofGapCount> IdentityProofGaps { get; init; } = [];
        public IReadOnlyList<IdentityDeferralCount> IdentityDeferrals { get; init; } = [];
        public IReadOnlyList<IdentityEvidenceRejectionCount> IdentityEvidenceRejections { get; init; } = [];
        public IReadOnlyList<FactTransitionCount> FactTransitions { get; init; } = [];
        public IReadOnlyList<EnrichmentOutcomeCount> Enrichment { get; init; } = [];
        public NominalEvidenceRecheckCounts NominalEvidenceRechecks { get; init; } = new(0, 0, 0, 0, 0);
        public NamedDocumentCitationRecheckCounts NamedDocumentCitationRechecks { get; init; } = new(0, 0, 0, null);
        public CorpusCounts Corpus { get; init; } = new(0, 0, 0, 0, 0, 0, 0, 0);
    }

    public sealed record IdentityDeferralCount(string Method, int RuleVersion, string Reason, int CandidateBudget, long Count);

    public sealed record IdentityEvidenceRejectionCount(string Method, int RuleVersion, string EvidenceBasis, string Reason, long Count);

    public sealed record FactTransitionCount(string FactKind, string ChangeKind, long Count);

    public sealed record CorpusCounts(long StoredObservationRowsAllEditions, long StoredPersonObservationRowsAllEditions,
        long StoredNominalDecisionObservationRowsAllEditions, long PublicSourceIdentities, long PublicCanonicalIdentities,
        long PublicSingleSourceCanonicalIdentities, long PublicMultisourceCanonicalIdentities,
        long PositionsWithCurrentPublicReconciledNominationEvidence);

    private const string RedactCadaAssertions = """
        INSERT INTO ingestion.withdrawal (source, scope, external_id)
        SELECT @source, @scope, @stableKey WHERE @stableKey <> @key
        ON CONFLICT DO NOTHING;

        WITH withdrawn AS (
            UPDATE ingestion.observation AS proof SET locator = 'Retiré'
            FROM ingestion.batch AS batch, ingestion.document AS document
            WHERE (proof.batch_id, batch.document_id) = (batch.id, document.id)
              AND proof.kind = 'administrative_assertion' AND batch.source = @source
              AND ((@scope = 'document' AND @key IN (document.external_id, document.url, batch.publication_scope))
                OR (@scope = 'observation' AND (@key = proof.external_id OR @stableKey = proof.source_record_id)))
            RETURNING proof.id
        )
        DELETE FROM ingestion.administrative_assertion_observation AS assertion
        USING withdrawn WHERE assertion.observation_id = withdrawn.id;
        """;

    private const string WithdrawEcologiePeriods = """
        INSERT INTO ingestion.withdrawal (source, scope, external_id)
        SELECT DISTINCT @source, 'observation', period.term_key
        FROM ingestion.ecologie_biography_period AS period
        WHERE period.term_key = @key OR @key = ANY(period.alias_keys)
        ON CONFLICT DO NOTHING
        """;

    private const string TargetAssemblyCollaboration = """
        WITH matched AS (
            SELECT observation.id FROM ingestion.batch AS batch
            JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.external_id = @key
            WHERE batch.source = @source
            UNION
            SELECT alias.observation_id FROM ingestion.observation_withdrawal_key AS alias
            WHERE alias.scope = 'observation' AND alias.external_id = @key
              AND starts_with(alias.external_id, 'assemblee:collaboration')
        ), target AS (
            SELECT observation.batch_id, membership.group_key, membership.member_key
            FROM matched
            JOIN ingestion.observation AS observation ON observation.id = matched.id
            JOIN ingestion.batch AS batch ON batch.id = observation.batch_id AND batch.source = @source
            JOIN ingestion.observation_exclusion_group AS membership ON membership.observation_id = observation.id
            WHERE observation.kind = 'position' AND observation.visibility = 'public'
              AND starts_with(membership.group_key, 'assemblee:collaborations:') AND membership.member_key IS NOT NULL
            ORDER BY batch.revision, observation.id
            LIMIT 1
        )

        """;

    private const string WithdrawAssemblyCollaborations = TargetAssemblyCollaboration + """
        INSERT INTO ingestion.withdrawal (source, scope, external_id)
        SELECT @source, 'observation', target.member_key FROM target
        ON CONFLICT DO NOTHING;

        """ + TargetAssemblyCollaboration + """
        INSERT INTO ingestion.withdrawal_group (source, group_key, retained_keys)
        SELECT @source, target.group_key, ARRAY(
            SELECT DISTINCT sibling.member_key
            FROM ingestion.observation AS observation
            JOIN ingestion.observation_exclusion_group AS sibling ON sibling.observation_id = observation.id
            WHERE observation.batch_id = target.batch_id AND observation.kind = 'position'
              AND observation.visibility = 'public' AND sibling.group_key = target.group_key
              AND sibling.member_key IS NOT NULL AND sibling.member_key <> target.member_key
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = @source
                    AND withdrawal.scope = 'observation' AND withdrawal.external_id = sibling.member_key
              )
        )
        FROM target
        ON CONFLICT (source, group_key) DO UPDATE SET retained_keys = ARRAY(
            SELECT unnest(ingestion.withdrawal_group.retained_keys)
            INTERSECT SELECT unnest(EXCLUDED.retained_keys)
        );
        """;

    private const string WithdrawObservationSuccessors = """
        INSERT INTO ingestion.withdrawal (source, scope, external_id)
        SELECT @source, alias.scope, alias.external_id
        FROM ingestion.batch AS batch
        JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.external_id = @key
        JOIN ingestion.observation_withdrawal_key AS alias ON alias.observation_id = observation.id AND alias.carry_forward
        WHERE batch.source = @source
        ON CONFLICT DO NOTHING;

        WITH target AS (
            SELECT observation.batch_id, exclusion.group_key
            FROM ingestion.batch AS batch
            JOIN ingestion.observation AS observation ON observation.batch_id = batch.id AND observation.external_id = @key
            JOIN ingestion.observation_exclusion_group AS exclusion ON exclusion.observation_id = observation.id
            LEFT JOIN knowledge.position AS published ON published.observation_id = observation.id
            WHERE batch.source = @source AND observation.visibility = 'public'
            ORDER BY (published.observation_id IS NOT NULL) DESC, batch.revision DESC LIMIT 1
        )
        INSERT INTO ingestion.withdrawal_group (source, group_key, retained_keys)
        SELECT @source, target.group_key, ARRAY(
            SELECT DISTINCT coalesce(exclusion.member_key, sibling.external_id)
            FROM ingestion.public_observation AS sibling
            JOIN ingestion.observation_exclusion_group AS exclusion ON exclusion.observation_id = sibling.id
            JOIN knowledge.position AS published ON published.observation_id = sibling.id
            WHERE exclusion.group_key = target.group_key AND sibling.batch_id = coalesce((
                -- A historical HATVP key may identify a mandate in the previous edition.
                SELECT current.id FROM knowledge.source_projection AS projection
                JOIN ingestion.batch AS current ON (current.source, current.revision) = (projection.source, projection.revision)
                WHERE @source = 'hatvp' AND projection.source = @source
            ), target.batch_id)
        )
        FROM target
        ON CONFLICT (source, group_key) DO UPDATE
        SET retained_keys = array_remove(ingestion.withdrawal_group.retained_keys, @key);
        """;
}
