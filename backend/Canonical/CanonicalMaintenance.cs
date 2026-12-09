using System.Data;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalMaintenance(NpgsqlDataSource dataSource, IdentityProjection projection)
{
    public async Task RecheckIdentityProofsAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition(IdentityResolution.Lock +
            "SELECT set_config('demotrack.fact_origin', 'startup_recheck', true);",
            transaction: transaction, cancellationToken: token));
        var pending = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "DELETE FROM knowledge.identity_proof_recheck RETURNING requested",
            transaction: transaction, cancellationToken: token));
        var nominalBudgetPending = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT FROM knowledge.nominal_candidate_budget_recheck)",
            transaction: transaction, cancellationToken: token));
        var nominalAffected = false;
        if (nominalBudgetPending)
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
            await CabinetPositionCorroboration.RefreshAsync(connection, transaction, null, token);
        }
        else
        {
            if (nominalAffected)
            {
                await GovernmentIdentityProjection.RecheckNominalChangesAsync(connection, transaction, token);
                await LobbyingDocumentaryIdentityProjection.RefreshSourceChangesAsync(connection, transaction, [],
                    upstreamChanged: true, token);
            }
            await CabinetPositionCorroboration.RefreshPendingAsync(connection, transaction, token);
        }
        await transaction.CommitAsync(token);
    }

    public async Task<IntegrityReport> CheckIntegrityAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.quality");
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY; SET LOCAL jit = off", transaction: transaction,
            cancellationToken: token));
        using var results = await connection.QueryMultipleAsync(new CommandDefinition("""
            WITH readable_proofs AS MATERIALIZED (
                SELECT id FROM ingestion.public_observation WHERE kind IN ('relationship', 'nominal_decision')
            ), unproved_relationships AS MATERIALIZED (
                SELECT observation_id FROM read_model.projected_relationship AS edge
                WHERE NOT EXISTS (SELECT FROM readable_proofs AS proof WHERE proof.id = edge.observation_id)
            ), unproved_decisions AS MATERIALIZED (
                SELECT observation_id FROM read_model.projected_nominal_decision AS decision
                WHERE NOT EXISTS (SELECT FROM readable_proofs AS proof WHERE proof.id = decision.observation_id)
            ), unproved_identity_decisions AS (
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('nominal_document', 2)
                  AND NOT EXISTS (
                      SELECT FROM read_model.nominal_identity_link_evidence AS proof
                      WHERE (proof.claim_observation_id, proof.decision_observation_id, proof.rule_version) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.rule_version)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('exact_provider_id', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.assemblee_identity_link_evidence AS proof
                      WHERE (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_id, proof.alias_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.claimant_id, candidate.subject_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed'
                  AND (candidate.method, candidate.rule_version) = ('exact_hatvp_parliament_declaration', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.hatvp_parliament_identity_link_evidence AS proof
                      WHERE (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_id, proof.alias_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.claimant_id, candidate.subject_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('government_appointment', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.government_identity_proof_evidence AS proof
                      WHERE (proof.dila_observation_id, proof.hatvp_declaration_observation_id, proof.canonical_id, proof.hatvp_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.claimant_id, candidate.subject_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('exact_legal_unit_siren', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.lobbying_legal_unit_identity_evidence AS proof
                      WHERE (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_id, proof.alias_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.claimant_id, candidate.subject_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('senate_biography_mandates', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.senate_biography_identity_link_evidence AS proof
                      WHERE (proof.canonical_observation_id, proof.alias_observation_id, proof.canonical_id, proof.alias_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.claimant_id, candidate.subject_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('official_position_affiliation', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.official_position_affiliation_link_evidence AS proof
                      WHERE (proof.claim_observation_id, proof.decision_observation_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('named_document_citation', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.named_document_citation_link_evidence AS proof
                      WHERE (proof.claim_observation_id, proof.decision_observation_id, proof.rule_version, proof.reference_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id, candidate.rule_version, candidate.reference_id)
                  )
                UNION ALL
                SELECT candidate.claim_observation_id
                FROM knowledge.identity_candidate AS candidate
                WHERE candidate.state = 'confirmed' AND (candidate.method, candidate.rule_version) = ('documented_lobbying_career', 1)
                  AND NOT EXISTS (
                      SELECT FROM read_model.visible_identity_links_for_pair(candidate.claimant_id, candidate.subject_id) AS proof
                      WHERE (proof.canonical_observation_id, proof.alias_observation_id) =
                            (candidate.claim_observation_id, candidate.decision_observation_id)
                        AND proof.method IN ('documented_parliamentary_career', 'lobbying_documented_management', 'lobbying_documented_cabinet')
                        AND read_model.identity_link_allows_publication(candidate.claimant_id, candidate.subject_id)
                  )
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
                   (SELECT count(*) FROM unproved_identity_decisions) AS ConfirmedIdentityDecisionsWithoutCurrentProof,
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

            SELECT method, rule_version AS RuleVersion, reason, candidate_budget AS CandidateBudget, count(*) AS Count
            FROM knowledge.identity_resolution_deferral
            WHERE closed_at IS NULL
            GROUP BY method, rule_version, reason, candidate_budget
            ORDER BY method, rule_version, reason, candidate_budget;

            SELECT fact_kind AS FactKind, change_kind AS ChangeKind, count(*) AS Count
            FROM events.reconciled_fact_transition
            GROUP BY fact_kind, change_kind
            ORDER BY fact_kind, change_kind;

            SELECT request.kind, coalesce(request.outcome, 'pending') AS Outcome, count(*) AS Count,
                   count(*) FILTER (WHERE request.lease_expires_at > statement_timestamp()) AS Leased,
                   count(*) FILTER (WHERE ready.due) AS Due,
                   count(*) FILTER (WHERE request.next_attempt_at IS NULL) AS WithoutScheduledRetry,
                   min(request.next_attempt_at) FILTER (WHERE ready.due) AS OldestDueAt,
                   max(cooldown.blocked_until) FILTER (WHERE cooldown.blocked_until > statement_timestamp()) AS ProviderBlockedUntil
            FROM knowledge.enrichment_request AS request
            LEFT JOIN knowledge.enrichment_provider_cooldown AS cooldown ON cooldown.provider = request.kind
            CROSS JOIN LATERAL (VALUES (request.next_attempt_at <= statement_timestamp()
                AND (request.lease_expires_at IS NULL OR request.lease_expires_at <= statement_timestamp()))) AS ready(due)
            GROUP BY request.kind, request.outcome
            ORDER BY request.kind, request.outcome NULLS FIRST;
            """, new { ObservationBatchAccepted.EventType, IdentityProjection.ConsumerName }, transaction,
            commandTimeout: 45, cancellationToken: token));
        var report = await results.ReadSingleAsync<IntegrityReport>();
        var decisionCounts = (await results.ReadAsync<IdentityDecisionCount>()).AsList();
        var deferrals = (await results.ReadAsync<IdentityDeferralCount>()).AsList();
        var factTransitions = (await results.ReadAsync<FactTransitionCount>()).AsList();
        var enrichment = (await results.ReadAsync<EnrichmentOutcomeCount>()).AsList();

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
            IdentityDecisions = decisionCounts, IdentityDeferrals = deferrals, FactTransitions = factTransitions,
            Enrichment = enrichment, Corpus = corpus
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

    public async Task<bool> RebuildAsync(string source, CancellationToken cancellationToken)
    {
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
        if (!withdrawalIsIndependent)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO ingestion.source (key) VALUES (@source) ON CONFLICT DO NOTHING;
                SELECT revision FROM ingestion.source WHERE key = @source FOR UPDATE
                """, new { source }, transaction, cancellationToken: cancellationToken));
        }
        if (source == HatvpConnector.Source)
            await GovernmentIdentityProjection.CaptureHatvpWithdrawalAsync(connection, transaction, scope, key, cancellationToken);

        var inserted = await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES (@source, @scope, @key) ON CONFLICT DO NOTHING
            """, new { source, scope, key }, transaction, cancellationToken: cancellationToken));
        var upstreamIdentityChanged = false;
        if (source == BercyBiographyConnector.Source && scope == "document" &&
            Uri.TryCreate(key, UriKind.Absolute, out var url) && url.Host == BercyBiographyConnector.Index.Host)
        {
            var permalink = BercyBiographyConnector.PermalinkKey(key);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO ingestion.withdrawal (source, scope, external_id)
                SELECT @source, 'document', 'permalink:' || @permalink
                UNION
                SELECT @source, 'document', 'publication:' || registered.publication_key
                FROM ingestion.bercy_publication_permalink AS registered
                WHERE registered.permalink_key = @permalink
                ON CONFLICT DO NOTHING
                """, new { source, permalink }, transaction, cancellationToken: cancellationToken));
        }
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
            await ExactIdentityResolution.RefreshWithdrawalsAsync(connection, transaction, source, scope, key, cancellationToken);

        if (inserted > 0)
        {
            await SenateBiographyIdentityProjection.RefreshWithdrawalAsync(connection, transaction, source, scope, cancellationToken);
            if (source != CanonicalHatvpParliamentIdentity.Source)
                await LobbyingDocumentaryIdentityProjection.RefreshSourceChangesAsync(connection, transaction,
                    [source], upstreamIdentityChanged, cancellationToken);
            await OfficialPositionAffiliationRule.RefreshWithdrawalsAsync(connection, transaction, source, cancellationToken);
            var opinionScopes = await NamedDocumentCitationRule.RefreshWithdrawalAsync(
                connection, transaction, source, scope, key, cancellationToken);
            if (opinionScopes is not null)
                await CabinetPositionCorroboration.RefreshOpinionScopesAsync(connection, transaction, opinionScopes, cancellationToken);
            else
                await CabinetPositionCorroboration.RefreshSourceAsync(connection, transaction, source, null, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static Task RefreshScopedIdentityWithdrawalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition("""
        SELECT read_model.refresh_scoped_identity_representatives(ARRAY(
            SELECT identity.entity_id
            FROM read_model.projected_identity AS identity
            JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (identity.source, identity.revision)
            -- HATVP already holds the resolution lock. Its withdrawals only change HATVP visibility,
            -- so leave representatives locked by other source publications alone.
            WHERE (batch.publication_scope <> '' OR (identity.source = @source AND EXISTS (
                    SELECT FROM knowledge.scope_projection WHERE source = identity.source
                  )))
              AND (@source <> 'hatvp' OR identity.source = @source)
              AND NOT EXISTS (SELECT FROM ingestion.public_observation WHERE id = identity.observation_id)
        ));
        """, new { source }, transaction, cancellationToken: token));

    public sealed record DocumentaryReviewCount(string Source, string Kind, long Count);

    public sealed record IdentityDecisionCount(string Method, int RuleVersion, string State, long Count);

    public sealed record EnrichmentOutcomeCount(string Kind, string Outcome, long Count, long Leased, long Due,
        long WithoutScheduledRetry, DateTime? OldestDueAt, DateTime? ProviderBlockedUntil);

    public sealed record IntegrityReport(DateTime CheckedAt, long ReadableRelationshipsWithoutProof,
        long ReadableDecisionsWithoutProof, long ImportsWithoutOutbox,
        long PublishedImportsAwaitingReceipt, long ConfirmedIdentityDecisionsWithoutCurrentProof,
        long AmbiguousIdentityCandidates, long ContradictedIdentityCandidates,
        long PositionFactEvidence, long PendingGovernmentIdentityRechecks, long PositionFactEvidenceDrift)
    {
        public IReadOnlyList<IdentityDecisionCount> IdentityDecisions { get; init; } = [];
        public IReadOnlyList<IdentityDeferralCount> IdentityDeferrals { get; init; } = [];
        public IReadOnlyList<FactTransitionCount> FactTransitions { get; init; } = [];
        public IReadOnlyList<EnrichmentOutcomeCount> Enrichment { get; init; } = [];
        public CorpusCounts Corpus { get; init; } = new(0, 0, 0, 0, 0, 0, 0, 0);
    }

    public sealed record IdentityDeferralCount(string Method, int RuleVersion, string Reason, int CandidateBudget, long Count);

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
            SELECT sibling.external_id
            FROM ingestion.public_observation AS sibling
            JOIN ingestion.observation_exclusion_group AS exclusion ON exclusion.observation_id = sibling.id
            JOIN knowledge.position AS published ON published.observation_id = sibling.id
            WHERE sibling.batch_id = target.batch_id AND exclusion.group_key = target.group_key
        )
        FROM target
        ON CONFLICT (source, group_key) DO UPDATE
        SET retained_keys = array_remove(ingestion.withdrawal_group.retained_keys, @key);
        """;
}
