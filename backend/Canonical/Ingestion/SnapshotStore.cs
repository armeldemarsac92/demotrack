using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record SnapshotResult(Guid? BatchId, long Revision, string Outcome, int Observations);

internal sealed partial class SnapshotStore(NpgsqlDataSource dataSource)
{
    public Task<SnapshotResult> AcceptAsync(ObservationSnapshot snapshot, CancellationToken cancellationToken,
        CollectionLease? collectionLease = null) =>
        AcceptAsync(snapshot, (connection, transaction, id, previous, token) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, token), cancellationToken,
            collectionLease: collectionLease);

    public Task<SnapshotResult> AcceptSenateHearingAsync(ObservationSnapshot snapshot, string selector,
        bool fromCatalogue, CancellationToken token, CollectionLease? collectionLease) =>
        AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken), token,
            collectionLease: collectionLease, senateHearing: new(fromCatalogue ? "catalogue" : "manual", selector));

    public Task<SnapshotResult> AcceptSenateSearchResultAsync(ObservationSnapshot snapshot, Uri report,
        EnrichmentClaim claim, DocumentarySearchInput? documentaryInput, CancellationToken token)
    {
        if (snapshot.Source != SenatHearingObservations.Source || claim.Kind != SenateAffiliationEnrichment.Source)
            throw new ArgumentException("Le rapport ne correspond pas à la recherche d’affiliation du Sénat.", nameof(snapshot));

        return AcceptAsync(snapshot, (connection, transaction, id, previous, cancellationToken) =>
            WriteObservationsAsync(snapshot, connection, transaction, id, previous, cancellationToken), token,
            claim, senateHearing: new("search", report.AbsoluteUri), documentaryInput: documentaryInput?.Fingerprint,
            documentaryPremiseObservationIds: documentaryInput?.PremiseObservationIds);
    }

    private sealed record SenateHearingCollection(string Mode, string Selector, string? Origin = null);

    internal static string ExecutionOrigin(EnrichmentExecution? enrichment, bool scheduled, bool operatorSelected) =>
        enrichment switch
        {
            EnrichmentExecution.Worker => "worker_enrichment",
            EnrichmentExecution.CommandLine => "cli_enrichment",
            null when scheduled && !operatorSelected => "scheduled_collection",
            null => "manual_import",
            _ => throw new ArgumentException("L’origine de la demande d’enrichissement est absente.", nameof(enrichment))
        };

    private const string HasCurrentScope = """
        SELECT EXISTS (
            SELECT FROM ingestion.source_scope WHERE (source, scope) = (@source, @scope)
        )
        """;

    public async Task<bool> HasCurrentScopeAsync(string source, string scope, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleAsync<bool>(new CommandDefinition(HasCurrentScope,
            new { source, scope }, cancellationToken: token));
    }

    internal async Task<SnapshotResult?> ReadAssemblyAnalysisEditionAsync(AssembleeHearingReport report, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await ReadHearingAnalysisEditionAsync(connection, null, AssembleeHearingConnector.Source,
            report.Key, null, report.HtmlUrl.AbsoluteUri, token);
    }

    internal async Task<SnapshotResult?> ReadSenateAnalysisEditionAsync(ObservationDocument document, Uri cover,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<SnapshotResult>(new CommandDefinition("""
            SELECT admitted.id AS "BatchId", COALESCE(admitted.revision, source.revision) AS "Revision",
                CASE WHEN status.withdrawn THEN 'withdrawn' ELSE 'unchanged' END AS "Outcome", 0 AS "Observations"
            FROM ingestion.source AS source
            LEFT JOIN LATERAL (
                SELECT batch.id, batch.revision, document.version
                FROM ingestion.source_scope AS current
                JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                    = (current.source, current.scope, current.revision)
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE (current.source, current.scope, document.sha256) = (@Source, @ExternalId, @Sha256)
                  AND EXISTS (
                      SELECT FROM knowledge.document_analysis_binding AS binding
                      WHERE binding.admitted_batch_id = batch.id
                        AND (binding.kind, binding.request_key) = (current.source, current.scope)
                        AND binding.document_aliases @> @aliases
                  )
            ) AS admitted ON true
            CROSS JOIN LATERAL (
                SELECT EXISTS (
                    SELECT FROM ingestion.withdrawal AS withdrawal
                    WHERE withdrawal.source = @Source AND (
                        (withdrawal.scope = 'document' AND knowledge.senate_analysis_withdrawal_matches(
                            @ExternalId, COALESCE(admitted.version, @Version), @Sha256, @aliases,
                            withdrawal.scope, withdrawal.external_id))
                        OR (withdrawal.scope = 'observation' AND withdrawal.external_id = @ExternalId)
                    )
                ) AS withdrawn
            ) AS status
            WHERE source.key = @Source AND (status.withdrawn OR admitted.id IS NOT NULL)
            """, new
        {
            Source = SenatHearingObservations.Source,
            document.ExternalId,
            document.Sha256,
            document.Version,
            aliases = new[] { document.Url, cover.AbsoluteUri }
        }, cancellationToken: token));
    }

    private static Task<SnapshotResult?> ReadHearingAnalysisEditionAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, string source, string scope, string? sha256, string? url, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<SnapshotResult>(new CommandDefinition("""
            SELECT NULL::uuid AS "BatchId", source.revision AS "Revision",
                CASE WHEN document.withdrawn THEN 'withdrawn' ELSE 'preserved-current-edition' END AS "Outcome",
                0 AS "Observations"
            FROM ingestion.source AS source
            LEFT JOIN knowledge.enrichment_request AS request ON (request.kind, request.request_key) = (@Source, @Scope)
            LEFT JOIN ingestion.document AS captured ON (captured.source, captured.id) = (request.kind, request.input_revision)
            CROSS JOIN LATERAL (
                SELECT @Url::text IS NOT NULL AND EXISTS (
                    SELECT FROM ingestion.withdrawal AS withdrawn
                    WHERE (withdrawn.source, withdrawn.scope) = (@Source, 'document')
                      AND withdrawn.external_id IN (@Scope, @Url)
                ) AS withdrawn,
                COALESCE(captured.version = 'observed-edition:' || @AssemblyContract, false) AS legacy_capture
            ) AS document
            WHERE source.key = @Source AND (document.withdrawn OR (
                -- Collection can replace a legacy marker with a recoverable capture.
                (@Url::text IS NULL OR NOT document.legacy_capture) AND (
                    EXISTS (
                        SELECT FROM ingestion.source_scope AS current
                        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                            = (current.source, current.scope, current.revision)
                        JOIN knowledge.document_analysis_binding AS binding ON binding.admitted_batch_id = batch.id
                            AND (binding.kind, binding.request_key) = (current.source, current.scope)
                        WHERE (current.source, current.scope) = (@Source, @Scope)
                    )
                    OR (@Source = @AssemblySource AND (starts_with(captured.version, 'analysis-input:' || @AssemblyContract || ':')
                        OR document.legacy_capture))
                    OR (captured.sha256 = @Sha256 AND starts_with(captured.version, 'analysis-input:' || @VerbatimContract || ':'))
                )
            ))
            """, new
        {
            Source = source,
            Scope = scope,
            Sha256 = sha256,
            Url = url,
            AssemblySource = AssembleeHearingConnector.Source,
            AssemblyContract = AssembleeHearingAnalysisEnrichment.Contract,
            VerbatimContract = SenateHearingAnalysisEnrichment.VerbatimOrganizationContract
        }, transaction, cancellationToken: token));

    public Task<SnapshotResult> AcceptLegalUnitAsync(ObservationSnapshot snapshot, LegalUnitDetails details,
        CancellationToken cancellationToken, EnrichmentClaim? claim = null) =>
        AcceptAsync(snapshot, async (connection, transaction, id, previous, token) =>
        {
            var count = await WriteObservationsAsync(snapshot, connection, transaction, id, previous, token);
            await CanonicalLegalUnits.PersistAsync(connection, transaction, id, details, token);
            return count;
        }, cancellationToken, claim, checkUnchangedSupport: (connection, transaction, id, token) =>
            CanonicalLegalUnits.HasAcceptanceSupportAsync(connection, transaction, id, details, token));

    public Task<SnapshotResult> AcceptBodaccMandateAsync(EnrichmentClaim claim, BodaccMandateCollection result,
        CancellationToken cancellationToken, BodaccAnalysisAdmission? analysis = null)
    {
        var notices = result.Attestation?.Sources.Select(evidence => evidence.Document)
            .OrderBy(document => document.ExternalId, StringComparer.Ordinal)
            .Select(document => new { document.ExternalId, document.Sha256 }).ToArray();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { result.PositionObservationId, result.Outcome, Siren = result.Attestation?.Siren, Notices = notices })));
        var document = new ObservationDocument($"bodacc:mandate-check:{claim.RequestKey}",
            result.CollectedAt.ToString("O", CultureInfo.InvariantCulture), "DILA / BODACC",
            "Vérification d’un mandat social déclaré",
            CanonicalBodaccMandates.CatalogueUrl,
            "Licence ouverte 2.0", result.CollectedAt, PublishedOn: null, sha256);
        var snapshot = new ObservationSnapshot(CanonicalBodaccMandates.Source, document, [], 1, 0,
            new Dictionary<string, int>(), PublicationScope: claim.RequestKey);
        return AcceptAsync(snapshot, (connection, transaction, id, previous, token) =>
            BodaccMandateStaging.PersistAsync(connection, transaction, id, claim.RequestKey, result, token),
            cancellationToken, claim, result,
            analysis: analysis is not null ? new AnalysisBinding(analysis.AttemptId, claim, analysis.Input, analysis.ResponseJson,
                publishes: true) : null);
    }

    public Task<SnapshotResult> AcceptAgasAsync(CollectedSenatAgas collected, CancellationToken cancellationToken,
        CollectionLease? collectionLease = null) =>
        AcceptAsync(collected.Snapshot, (connection, transaction, id, previous, token) =>
            CanonicalSenatAgas.PersistAsync(connection, transaction, id, collected.Details, token), cancellationToken,
            collectionLease: collectionLease, checkUnchangedSupport: (connection, transaction, _, token) =>
                CanonicalSenatAgas.HasCurrentReferenceAsync(connection, transaction, collected.Details, token));

    public async Task RecordBodaccCorrectionsAsync(IReadOnlyList<string> noticeIds, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT 'bodacc', 'document', notice_id FROM unnest(@ids) AS notice(notice_id)
            ON CONFLICT DO NOTHING
            """, new { ids = noticeIds.ToArray() }, cancellationToken: token));
    }

    public async Task<SnapshotResult> AcceptProcurementAsync(string period, IAsyncEnumerable<CollectedPublicContract> records,
        CancellationToken cancellationToken, Func<(int Received, int Rejected)>? readCounts = null,
        CollectionLease? collectionLease = null)
    {
        await using var cursor = records.GetAsyncEnumerator(cancellationToken);
        if (!await cursor.MoveNextAsync())
            throw new InvalidDataException("Aucun marché DECP muni d’un identifiant acheteur exploitable.");

        var snapshot = new ObservationSnapshot(DecpConnector.Source, cursor.Current.Document, [], 0, 0,
            new Dictionary<string, int> { ["public_contract"] = 1 }, PublicationScope: period);
        return await AcceptAsync(snapshot, async (connection, transaction, id, previous, token) =>
        {
            var coverage = await PublicContractStaging.CopyAsync(connection, transaction, cursor, token);
            ValidateCoverage(snapshot, [], new Dictionary<string, int> { ["public_contract"] = coverage.Contracts });
            if (previous.FirstOrDefault() is { } current)
                await PublicContractStaging.ValidateReplacementAsync(connection, transaction, current.BatchId, token);

            var (received, rejected) = readCounts?.Invoke() ?? (coverage.Occurrences, 0);
            if (received < 0 || rejected < 0 || received - rejected != coverage.Occurrences)
                throw new InvalidDataException("Le nombre d’occurrences DECP ne correspond pas au bilan du fichier.");

            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
                VALUES (@id, 'public_contract', @Contracts), (@id, 'contract_occurrence', @Occurrences);
                UPDATE ingestion.batch SET received = @received, rejected = @rejected WHERE id = @id
                """, new { id, coverage.Contracts, coverage.Occurrences, received, rejected }, transaction, cancellationToken: token));
            return await PublicContractStaging.PersistAsync(connection, transaction, id, coverage.Occurrences, token);
        }, cancellationToken, collectionLease: collectionLease);
    }

    public async Task<SnapshotResult> AcceptParliamentAsync(string source, IAsyncEnumerable<CollectedBallot> ballots,
        CancellationToken cancellationToken, CollectionLease? collectionLease = null)
    {
        await using var cursor = ballots.GetAsyncEnumerator(cancellationToken);
        if (!await cursor.MoveNextAsync())
            throw new InvalidDataException("Aucun scrutin n’a été lu.");

        var first = cursor.Current;
        var snapshot = new ObservationSnapshot(source, first.Document, [],
            first.PositionsWithoutBallot, first.PositionsWithoutBallot,
            new Dictionary<string, int> { ["ballot"] = 1_000, ["vote"] = 100_000 });
        return await AcceptAsync(snapshot, async (connection, transaction, id, previous, token) =>
        {
            var coverage = await ParliamentBallotStaging.CopyAsync(connection, transaction, cursor, token);
            ValidateCoverage(snapshot, previous, new Dictionary<string, int> { ["ballot"] = coverage.Ballots, ["vote"] = coverage.Votes });
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
                VALUES (@id, 'ballot', @Ballots), (@id, 'vote', @Votes);
                UPDATE ingestion.batch SET received = received + @Ballots + @Votes WHERE id = @id
                """, new { id, coverage.Ballots, coverage.Votes }, transaction, cancellationToken: token));
            return await ParliamentBallotStaging.PersistAsync(connection, transaction, id, snapshot.Source, coverage.Ballots, token);
        }, cancellationToken, collectionLease: collectionLease);
    }

    public async Task<SnapshotResult> AcceptAmendmentsAsync(string source, int year,
        IAsyncEnumerable<CollectedAmendment> amendments, CancellationToken cancellationToken,
        CollectionLease? collectionLease = null)
    {
        await using var cursor = amendments.GetAsyncEnumerator(cancellationToken);
        if (!await cursor.MoveNextAsync())
            throw new InvalidDataException("Aucun amendement parlementaire exploitable dans cette édition.");
        var document = cursor.Current.Document;
        if (document.ProviderUpdatedAt is null)
            throw new InvalidDataException("L’archive des amendements n’indique pas de date officielle de mise à jour.");

        var snapshot = new ObservationSnapshot(source, document, [], 0, 0,
            new Dictionary<string, int> { ["amendment"] = 1, ["amendment_author"] = 0 },
            PublicationScope: year.ToString(CultureInfo.InvariantCulture));
        return await AcceptAsync(snapshot, async (connection, transaction, id, previous, token) =>
        {
            var coverage = await ParliamentAmendmentStaging.CopyAsync(connection, transaction, cursor, token);
            ValidateCoverage(snapshot, previous, new Dictionary<string, int>
            {
                ["amendment"] = coverage.Amendments,
                ["amendment_author"] = coverage.Authors
            });
            var count = await ParliamentAmendmentStaging.PersistAsync(connection, transaction, id, token);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
                VALUES (@id, 'amendment', @Amendments), (@id, 'amendment_author', @Authors);
                UPDATE ingestion.batch SET received = @Amendments + @Authors WHERE id = @id;

                INSERT INTO ingestion.parliament_amendment_latest AS current (
                    source, amendment_key, edition_updated_at, revision, batch_id, observation_id)
                SELECT batch.source, proof.external_id, document.provider_updated_at, batch.revision,
                       batch.id, amendment.observation_id
                FROM ingestion.parliament_amendment_observation AS amendment
                JOIN ingestion.observation AS proof ON proof.id = amendment.observation_id
                JOIN ingestion.batch AS batch ON batch.id = amendment.batch_id
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE amendment.batch_id = @id
                ON CONFLICT (source, amendment_key) DO UPDATE
                SET edition_updated_at = EXCLUDED.edition_updated_at, revision = EXCLUDED.revision,
                    batch_id = EXCLUDED.batch_id, observation_id = EXCLUDED.observation_id, removed = false
                WHERE (EXCLUDED.edition_updated_at, EXCLUDED.revision) > (current.edition_updated_at, current.revision);

                UPDATE ingestion.parliament_amendment_latest AS current
                SET edition_updated_at = document.provider_updated_at, revision = incoming.revision, removed = true
                FROM ingestion.batch AS former, ingestion.batch AS incoming
                JOIN ingestion.document AS document ON document.id = incoming.document_id
                WHERE incoming.id = @id AND former.id <> incoming.id
                  AND (former.source, former.publication_scope) = (incoming.source, incoming.publication_scope)
                  AND (current.source, current.batch_id) = (former.source, former.id)
                  AND (document.provider_updated_at, incoming.revision) > (current.edition_updated_at, current.revision);
                """, new { id, coverage.Amendments, coverage.Authors }, transaction, cancellationToken: token));
            return count;
        }, cancellationToken, collectionLease: collectionLease);
    }

    private delegate Task<int> WriteSnapshot(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        IReadOnlyList<Coverage> previous, CancellationToken token);

    private delegate Task<bool> CheckBatchSupport(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid batchId, CancellationToken token);

    private async Task<SnapshotResult> AcceptAsync(ObservationSnapshot snapshot, WriteSnapshot write,
        CancellationToken cancellationToken, EnrichmentClaim? claim = null, BodaccMandateCollection? bodacc = null,
        CollectionLease? collectionLease = null, EvidenceCatalogueReference? supportingEvidence = null,
        SenateHearingCollection? senateHearing = null, CheckBatchSupport? checkUnchangedSupport = null,
        bool requireGroupeSosCorrection = false, byte[]? documentaryInput = null,
        long[]? documentaryPremiseObservationIds = null, AnalysisBinding? analysis = null, string[]? ecologieWithdrawals = null)
    {
        var bodaccPositionId = bodacc?.PositionObservationId;
        if (HistoricalManualSources.Contains(snapshot.Source))
            throw new InvalidOperationException($"La source historique {snapshot.Source} ne reçoit plus de lots.");

        if (collectionLease is not null && collectionLease.Source != snapshot.Source)
            throw new ArgumentException("La source du bail diffère de celle de l’observation.", nameof(collectionLease));

        var executionOrigin = senateHearing?.Origin ?? (senateHearing is { Mode: "manual" } ? "manual_import"
            : ExecutionOrigin(claim?.Execution, scheduled: collectionLease is not null, operatorSelected: false));
        var scope = snapshot.PublicationScope ?? "";
        var stagesProposal = analysis is { Publishes: false };
        var publishesAnalysis = analysis is { Publishes: true };
        var documentaryReview = DocumentaryReviewStaging.IsSource(snapshot.Source);
        var rne = snapshot.Source == InpiConnector.Source;
        var jorfAttributions = snapshot.Source == JorfAttributionObservations.Source;
        if (documentaryReview && (scope.Length == 0 || snapshot.Observations.Any(observation =>
            observation.Evidence.IsPublic || observation is not DocumentaryReviewObservation)))
            throw new InvalidDataException("Le lot documentaire doit être restreint et rattaché à un périmètre de source.");

        using var activity = Telemetry.Activities.StartActivity("canonical.import");
        activity?.SetTag("source", snapshot.Source);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Task<int> ExecuteAsync(string sql, object? args = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, args, transaction, cancellationToken: cancellationToken));

        Task RecordSenateHearingCollectionAsync(Guid batchId) => senateHearing is { } hearing
            ? ExecuteAsync("""
                INSERT INTO ingestion.senate_hearing_collection AS seen
                    (batch_id, mode, selector, first_checked_at, last_checked_at)
                VALUES (@batchId, @Mode, @Selector, @CollectedAt, @CollectedAt)
                ON CONFLICT (batch_id, mode) DO UPDATE SET
                    selector = CASE WHEN EXCLUDED.first_checked_at < seen.first_checked_at
                                    THEN EXCLUDED.selector ELSE seen.selector END,
                    first_checked_at = LEAST(seen.first_checked_at, EXCLUDED.first_checked_at),
                    last_checked_at = GREATEST(seen.last_checked_at, EXCLUDED.last_checked_at)
                """, new { batchId, hearing.Mode, hearing.Selector, snapshot.Document.CollectedAt })
            : Task.CompletedTask;

        // The base stock and its withdrawals must stay fixed through attribution acceptance.
        if (jorfAttributions)
            await ExecuteAsync("INSERT INTO ingestion.source (key) VALUES ('jorf') ON CONFLICT DO NOTHING");
        var supportingSource = jorfAttributions ? JorfConnector.Source
            : supportingEvidence is not null ? EthicsConnector.Source
            : snapshot.Source == SenatAgasConnector.Source ? SenatConnector.Source : null;
        if (supportingSource is not null)
            await ExecuteAsync("SELECT revision FROM ingestion.source WHERE key = @supportingSource FOR SHARE",
                new { supportingSource });
        if (snapshot.Source == EmployerAffiliationConnector.Source)
            await ExecuteAsync("""
                SELECT revision FROM ingestion.source WHERE key IN
                    ('assemblee-hearings', 'entreprises', 'ethics', 'hatvp-mobility-opinions', 'jorf', 'lobbying')
                ORDER BY key FOR SHARE
                """);
        await ExecuteAsync("INSERT INTO ingestion.source (key) VALUES (@Source) ON CONFLICT DO NOTHING", snapshot);
        var revision = await connection.QuerySingleAsync<long>(new CommandDefinition(
            "SELECT revision FROM ingestion.source WHERE key = @Source FOR NO KEY UPDATE",
            new { snapshot.Source }, transaction, cancellationToken: cancellationToken));
        if (analysis?.ExpectedSourceRevision is { } expectedRevision && revision != expectedRevision)
            return new SnapshotResult(null, revision, "superseded", 0);

        if (snapshot.Source == HatvpConnector.Source && analysis is null)
        {
            if (snapshot.Document.Version.StartsWith(HatvpObservations.ApprovedDocumentVersionPrefix, StringComparison.Ordinal))
                throw new ArgumentException("Cette édition HATVP doit être admise avec sa réponse enregistrée.", nameof(snapshot));

            var outcome = await connection.QuerySingleAsync<string?>(new CommandDefinition("""
                SELECT CASE WHEN source.last_biography_capture_at > @collectedAt THEN 'superseded'
                    WHEN starts_with(document.version, @prefix) THEN 'preserved-current-edition' END
                FROM ingestion.source AS source
                LEFT JOIN ingestion.batch AS batch ON (batch.source, batch.revision) = (source.key, source.revision)
                LEFT JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE source.key = @Source
                """, new { snapshot.Source, collectedAt = snapshot.Document.CollectedAt.ToUniversalTime(),
                    prefix = HatvpObservations.ApprovedDocumentVersionPrefix },
                transaction, cancellationToken: cancellationToken));
            if (outcome is not null)
                return new SnapshotResult(null, revision, outcome, 0);
        }

        if (ecologieWithdrawals is not null)
        {
            if (await BiographyAnalysisCollections.RecordCaptureAsync(connection, transaction,
                    snapshot.Source, snapshot.Document.CollectedAt, cancellationToken) is null)
                return new SnapshotResult(null, revision, "superseded", 0);
            await BiographyAnalysisCollections.InvalidateOlderRequestsAsync(connection, transaction,
                snapshot.Source, "ecologie-capture-changed", snapshot.Document.CollectedAt, [], null, cancellationToken);
        }

        Task<bool> HasUnchangedSupportAsync(Guid batchId) => checkUnchangedSupport is null ? Task.FromResult(true)
            : checkUnchangedSupport(connection, transaction, batchId, cancellationToken);

        async Task<SnapshotResult> CommitResultAsync(SnapshotResult result, bool recordOrigin = true)
        {
            if (recordOrigin && result.BatchId is { } batchId)
            {
                await ExecuteAsync("""
                    INSERT INTO ingestion.batch_origin (batch_id, execution_origin, introduced)
                    VALUES (@batchId, @executionOrigin, @introduced)
                    ON CONFLICT (batch_id, execution_origin) DO NOTHING
                    """, new { batchId, executionOrigin, introduced = result.Outcome == "accepted" });
            }
            if (claim is not null)
            {
                if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, cancellationToken))
                    return new SnapshotResult(null, revision, "superseded", 0);

                if (analysis is { Publishes: false } && result.BatchId is { } proposalBatch)
                {
                    await analysis.LinkProposalAsync(connection, transaction, proposalBatch, cancellationToken);
                }
                else if (recordOrigin && result is { Outcome: "accepted", BatchId: { } acceptedBatch })
                {
                    if (analysis is { Publishes: true })
                        await analysis.LinkPublicationAsync(connection, transaction, acceptedBatch, cancellationToken);

                    var requestedSiren = snapshot.Source == EntrepriseConnector.Source &&
                        snapshot.Source == claim.Kind && scope == claim.RequestKey;
                    var inputObservation = bodaccPositionId ?? supportingEvidence?.ObservationId;
                    // The proof may still be valid when the exact input or priority no longer has the original attribution.
                    if (claim.AdmissionEventId is { } admissionEventId &&
                        (requestedSiren || inputObservation is not null || documentaryInput is not null))
                        await ExecuteAsync("""
                            INSERT INTO ingestion.batch_enrichment_admission (batch_id, admission_event_id)
                            SELECT @acceptedBatch, request.admission_event_id
                            FROM knowledge.enrichment_request AS request
                            JOIN events.event_journal AS admission ON admission.event_id = request.admission_event_id
                            WHERE (request.kind, request.request_key, request.lease_token) = (@Kind, @RequestKey, @LeaseToken)
                              AND request.admission_event_id = @admissionEventId
                              AND (@requestedSiren OR request.documentary_input = @documentaryInput OR EXISTS (
                                  SELECT FROM ingestion.observation AS input
                                  WHERE input.id = @inputObservation AND input.batch_id = admission.import_id))
                            """, new
                            {
                                acceptedBatch, admissionEventId, claim.Kind, claim.RequestKey, claim.LeaseToken,
                                requestedSiren, documentaryInput, inputObservation
                            });

                    // A search result can use a document scope different from its request key.
                    if (claim.Execution == EnrichmentExecution.Worker && (requestedSiren || documentaryInput is not null))
                        await ExecuteAsync("""
                            INSERT INTO ingestion.batch_documentary_admission (
                                batch_id, anchor_event_id, input_hash, proof_groups, context_event_ids, context_observation_ids
                            )
                            SELECT @acceptedBatch, documentary_anchor_event_id, documentary_input, documentary_proof_groups,
                                   documentary_context_event_ids, documentary_context_observation_ids
                            FROM knowledge.enrichment_request
                            WHERE (kind, request_key, lease_token, input_revision, documentary_generation)
                                = (@Kind, @RequestKey, @LeaseToken, @InputRevision, @DocumentaryGeneration)
                              AND documentary_anchor_event_id IS NOT NULL
                              AND (@requestedSiren OR documentary_input = @documentaryInput)
                              AND (@documentaryPremiseObservationIds::bigint[] IS NULL
                                   OR documentary_context_observation_ids = @documentaryPremiseObservationIds)
                            """, new
                            {
                                acceptedBatch, claim.Kind, claim.RequestKey, claim.LeaseToken, claim.InputRevision,
                                claim.DocumentaryGeneration, requestedSiren, documentaryInput, documentaryPremiseObservationIds
                            });
                }
            }
            if (collectionLease is not null)
                await CollectionScheduleStore.FenceAsync(connection, transaction, collectionLease, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }

        if (senateHearing is not null && snapshot.Observations.Count == 0 &&
            !await connection.QuerySingleAsync<bool>(new CommandDefinition(HasCurrentScope,
                new { source = snapshot.Source, scope }, transaction, cancellationToken: cancellationToken)))
            return new SnapshotResult(null, 0, "no-result", 0);

        if (bodaccPositionId is { } positionId &&
            !await BodaccMandateStaging.IsCurrentAsync(connection, transaction, positionId, cancellationToken))
            return new SnapshotResult(null, revision, "superseded", 0);
        if (claim is not null && !await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, cancellationToken))
            return new SnapshotResult(null, revision, "superseded", 0);

        if (requireGroupeSosCorrection &&
            !await IsGroupeSosCorrectionAsync(snapshot, scope, connection, transaction, cancellationToken))
            return new SnapshotResult(null, revision, "no-result", 0);

        if (snapshot.Source == EmployerAffiliationConnector.Source && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM knowledge.employer_affiliation_needed
                WHERE request_key = @scope AND legal_organization_observation_id IS NOT NULL
            )
            """, new { scope }, transaction, cancellationToken: cancellationToken)))
            return new SnapshotResult(null, revision, "superseded", 0);

        var binding = analysis is not null
            ? await analysis.LockAsync(connection, transaction, cancellationToken) : null;
        if (binding is { Withdrawn: true })
            return new SnapshotResult(null, revision, "withdrawn", 0);
        if (analysis is not null && binding is not { ResponseCurrent: true })
            return new SnapshotResult(null, revision, "superseded", 0);

        if (bodacc is { Attestation: { } attestation } &&
            await BodaccMandateStaging.HasWithdrawnNoticeAsync(connection, transaction, attestation, cancellationToken))
            return new SnapshotResult(null, revision, "withdrawn", 0);
        if (bodacc is { Attestation: null, ExplicitDeparture: false, PositionObservationId: { } unresolvedPositionId } &&
            await BodaccMandateStaging.HasConfirmedCheckAsync(connection, transaction, unresolvedPositionId, cancellationToken))
            return new SnapshotResult(null, revision, "preserved-current-edition", 0);

        if (supportingEvidence is { } support && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            EvidenceIsCurrent, new { support.ObservationId, support.RequestKey, support.OpinionOn, snapshot.Document.Url }, transaction,
            cancellationToken: cancellationToken)))
            return new SnapshotResult(null, revision, "superseded", 0);

        if (rne)
        {
            var prepared = await CanonicalRneObservations.PrepareAcceptanceAsync(
                connection, transaction, snapshot, revision, cancellationToken);
            if (prepared.Result is { } result)
                return prepared.Commit ? await CommitResultAsync(result) : result;
            snapshot = prepared.Snapshot;
        }

        var document = snapshot.Document;
        var registry = snapshot.Source == EntrepriseConnector.Source;
        var capturedCatalogue = UsesCollectionOrder(snapshot);
        var stockArticles = snapshot.JorfStockArticleBaseId is not null;

        var additionalWithdrawalKeys = snapshot.DocumentWithdrawalAliases ?? [];
        if (snapshot.Source is CadaConnector.Source or HatvpMobilityOpinionObservations.Source
            or AssembleeHearingConnector.Source or EmployerAffiliationConnector.Source)
            additionalWithdrawalKeys = [.. additionalWithdrawalKeys, document.Url, scope];
        Task<bool> DocumentWithdrawnAsync() => rne
            ? CanonicalRneObservations.DocumentWithdrawnAsync(connection, transaction, snapshot, cancellationToken)
            : connection.QuerySingleAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
              SELECT FROM ingestion.withdrawal
              WHERE source = @Source AND scope = 'document'
                AND external_id = ANY (
                    ingestion.document_withdrawal_keys(@Source, @ExternalId, @Version, @Sha256) || @additionalWithdrawalKeys
                )
            )
            """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256, additionalWithdrawalKeys },
            transaction, cancellationToken: cancellationToken));

        if (!rne && await DocumentWithdrawnAsync())
            return new SnapshotResult(null, revision, "withdrawn", 0);

        if (jorfAttributions)
        {
            var stockStatus = await connection.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT ingestion.jorf_holder_stock_status(@EditionOrder, @ExternalId, @Url, @Version, @Sha256)
                """, new { snapshot.EditionOrder, document.ExternalId, document.Url, document.Version, document.Sha256 },
                transaction, cancellationToken: cancellationToken));
            if (stockStatus != "current")
                return new SnapshotResult(null, revision, stockStatus, 0);
        }

        if (stockArticles && await ValidateJorfStockArticleBatchAsync(snapshot, connection, transaction,
                cancellationToken) is { } stockResult)
        {
            return stockResult.Outcome == "unchanged"
                ? await CommitResultAsync(stockResult)
                : stockResult with { Revision = revision };
        }

        if (binding is { BoundBatchId: { } boundBatch, BoundRevision: { } boundRevision })
            return new SnapshotResult(boundBatch, boundRevision, "unchanged", 0);
        if (binding is { ReusableBatchId: { } reusableBatch, ReusableRevision: { } reusableRevision })
            return await CommitResultAsync(new SnapshotResult(reusableBatch, reusableRevision, "unchanged", 0));

        if (analysis is { Publishes: true, IsBiographyCollection: false } &&
            snapshot.Source != CanonicalBodaccMandates.Source &&
            await analysis.CheckPublicationAsync(connection, transaction, snapshot, revision, cancellationToken) is { } publication)
            return publication;

        if (snapshot.Source is (SenatHearingObservations.Source or AssembleeHearingConnector.Source) && analysis is null &&
            await ReadHearingAnalysisEditionAsync(connection, transaction, snapshot.Source, scope, document.Sha256,
                null, cancellationToken) is { } protectedEdition)
            return protectedEdition;

        // A PDF fallback can read only part of the roster, so absence alone cannot remove a public affiliation.
        if (senateHearing is not null && document.Version.StartsWith(SenatHearingObservations.PdfVersionPrefix, StringComparison.Ordinal))
        {
            var positions = snapshot.Observations.OfType<PositionObservation>()
                .Select(position => position.Evidence.ExternalId).ToArray();
            var preserved = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                SELECT NOT EXISTS (
                    SELECT FROM ingestion.source_scope AS current
                    JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                        = (current.source, current.scope, current.revision)
                    JOIN ingestion.document AS document ON (document.source, document.id) = (batch.source, batch.document_id)
                    WHERE (current.source, current.scope) = (@Source, @scope) AND (
                        NOT starts_with(document.version, @pdfPrefix) OR EXISTS (
                            SELECT FROM ingestion.observation AS previous
                            WHERE previous.batch_id = batch.id AND previous.kind = 'position'
                                AND NOT (previous.external_id = ANY(@positions))
                                AND EXISTS (SELECT FROM ingestion.public_observation_by_id(previous.id))
                        )
                    )
                )
                """, new { snapshot.Source, scope, positions, pdfPrefix = SenatHearingObservations.PdfVersionPrefix },
                transaction, cancellationToken: cancellationToken));
            if (!preserved)
                return new SnapshotResult(null, revision, "partial", 0);
        }

        var existing = capturedCatalogue || rne || stockArticles ? null : await connection.QuerySingleOrDefaultAsync<ExistingBatch>(new CommandDefinition(
            """
            SELECT batch.id, batch.revision,
                   (CASE
                       WHEN batch.publication_scope <> @scope THEN false
                       WHEN batch.publication_mode = 'incremental' THEN
                           coalesce(batch.edition_order > (
                               SELECT stock.edition_order FROM ingestion.batch AS stock
                               WHERE stock.source = batch.source AND stock.publication_mode = 'snapshot'
                                 AND stock.publication_scope = ''
                               ORDER BY stock.revision DESC LIMIT 1
                           ), false)
                           AND NOT EXISTS (
                               SELECT FROM ingestion.batch AS remapped
                               WHERE remapped.source = batch.source AND remapped.publication_mode = 'incremental'
                                 AND remapped.publication_scope = ''
                                 AND remapped.edition_order = batch.edition_order AND remapped.revision > batch.revision
                           )
                       WHEN @scope <> '' THEN EXISTS (
                           SELECT FROM ingestion.source_scope AS current
                           WHERE (current.source, current.scope, current.revision) = (batch.source, @scope, batch.revision)
                       )
                       ELSE NOT EXISTS (
                           SELECT FROM ingestion.batch AS newer
                           WHERE newer.source = batch.source AND newer.publication_mode = 'snapshot'
                             AND newer.publication_scope = '' AND newer.revision > batch.revision
                       )
                   END AND (NOT @registry OR NOT EXISTS (
                       SELECT FROM ingestion.legal_unit_watermark
                       WHERE siren = @scope AND observed_at > @CollectedAt
                   ))) AS CanRecordOrigin
            FROM ingestion.batch AS batch
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE document.source = @Source AND document.external_id = @ExternalId AND document.version = @Version
              AND document.sha256 = @Sha256 AND batch.contract_version = @ContractVersion
            """,
            new { snapshot.Source, scope, registry, document.CollectedAt, document.ExternalId, document.Version,
                document.Sha256, ObservationSnapshot.ContractVersion },
            transaction, cancellationToken: cancellationToken));
        if (existing is not null)
        {
            // Keep the legacy result when an exact match no longer qualifies for origin attribution.
            var unchanged = new SnapshotResult(existing.Id, existing.Revision, "unchanged", 0);
            return existing.CanRecordOrigin && await HasUnchangedSupportAsync(existing.Id)
                ? await CommitResultAsync(unchanged) : unchanged;
        }

        var incremental = snapshot.ReplacedArticles is not null && !stockArticles;
        if (snapshot.ReplacedNominalTexts is not null && (!incremental || snapshot.Source != JorfConnector.Source))
            throw new InvalidDataException("Seule une archive quotidienne JORF peut modifier le périmètre des versions d’acte.");
        if (snapshot.RemovedNominalObjects is { Count: > 0 } &&
            (!incremental || snapshot.Source != JorfConnector.Source || scope.Length != 0))
            throw new InvalidDataException("Seule une archive quotidienne JORF peut retirer des objets JORF.");
        if (registry)
        {
            var latest = await connection.QuerySingleOrDefaultAsync<RegistryWatermark>(new CommandDefinition(
                """
                SELECT observed_at > @CollectedAt AS Superseded,
                       observed_at = @CollectedAt AND sha256 <> @Sha256 AS Conflicting
                FROM ingestion.legal_unit_watermark WHERE siren = @scope
                """, new { scope, document.CollectedAt, document.Sha256 }, transaction, cancellationToken: cancellationToken));
            if (latest is not null)
            {
                if (latest.Superseded)
                    return new SnapshotResult(null, revision, "superseded", 0);
                if (latest.Conflicting)
                    throw new InvalidDataException("Deux observations de registre du même instant diffèrent.");
            }
        }

        Task RecordRegistryObservationAsync() => ExecuteAsync(
            """
            INSERT INTO ingestion.legal_unit_watermark (siren, observed_at, sha256) VALUES (@scope, @CollectedAt, @Sha256)
            ON CONFLICT (siren) DO UPDATE SET observed_at = EXCLUDED.observed_at, sha256 = EXCLUDED.sha256
            """, new { scope, document.CollectedAt, document.Sha256 });

        async Task<bool> RegistryAcronymNeedsPublicationAsync(Guid batchId)
        {
            if (snapshot.Observations.OfType<OrganizationObservation>()
                .FirstOrDefault(observation => observation.Acronym is not null) is not { } organization)
                return false;

            return await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT FROM ingestion.legal_unit_observation AS unit
                    JOIN ingestion.organization_observation AS previous ON previous.batch_id = unit.batch_id
                    JOIN ingestion.public_observation AS proof ON proof.id = previous.observation_id
                    WHERE unit.batch_id = @batchId AND unit.siren = @scope AND unit.outcome = 'checked'
                      AND previous.source_entity_id = @SourceEntityId AND previous.organization_kind = 'legal_unit'
                      AND previous.acronym IS NULL
                )
                """, new { batchId, scope, organization.SourceEntityId }, transaction, cancellationToken: cancellationToken));
        }

        IReadOnlyList<Coverage> previous = [];
        var withdrawalsOnly = false;
        if (incremental)
        {
            withdrawalsOnly = !await ValidateIncrementalAsync(snapshot, connection, transaction, cancellationToken);
            if (withdrawalsOnly && snapshot.RemovedNominalObjects is not { Count: > 0 })
                return new SnapshotResult(null, revision, "superseded", 0);
        }
        else if (!rne && !stockArticles)
        {
            previous = await ValidateSnapshotAsync(snapshot, scope, connection, transaction, cancellationToken);
            if (snapshot.Source == LobbyingConnector.Source && previous.FirstOrDefault() is { } formerLobbying
                && RemapsSameEdition(snapshot, formerLobbying) && formerLobbying.ProviderUpdatedAt is { } knownUpdate
                && (document.ProviderUpdatedAt is null || document.ProviderUpdatedAt.Value.UtcDateTime < knownUpdate))
            {
                // Different HTTP responses can give the same register bytes different Last-Modified values.
                document = document with { ProviderUpdatedAt = new DateTimeOffset(knownUpdate, TimeSpan.Zero) };
            }
            if (registry && previous.FirstOrDefault() is { } current &&
                current.Sha256 == document.Sha256 && !await RegistryAcronymNeedsPublicationAsync(current.BatchId))
            {
                await RecordRegistryObservationAsync();
                return await CommitResultAsync(new SnapshotResult(current.BatchId, current.Revision, "unchanged", 0),
                    recordOrigin: await HasUnchangedSupportAsync(current.BatchId));
            }
            if (bodacc is not null && previous.FirstOrDefault() is { } former)
            {
                var unchanged = new SnapshotResult(former.BatchId, former.Revision, "unchanged", 0);
                if (former.Sha256 == document.Sha256)
                    return await CommitResultAsync(unchanged);

                // The response confirms the existing proofs. Their original publication and digests stay intact.
                if (publishesAnalysis && await BodaccMandateStaging.MatchesPublicLegacyMandateAsync(connection, transaction,
                        former.BatchId, scope, bodacc, cancellationToken))
                    return await CommitResultAsync(unchanged, recordOrigin: false);
            }
            if (capturedCatalogue)
            {
                var previousCatalogue = previous.FirstOrDefault();
                var versionPrefix = document.Version + ":capture:";
                if (previousCatalogue is { } catalogue)
                {
                    if (ecologieWithdrawals is not null &&
                        !await PreservesBiographyProofsAsync(connection, transaction, catalogue.BatchId, null,
                            ecologieWithdrawals, cancellationToken))
                        return await CommitResultAsync(new SnapshotResult(null, revision, "preserved-current-edition", 0));

                    // A publication can reuse only the admitted Responses batch checked earlier.
                    if (!publishesAnalysis && catalogue.ExternalId == document.ExternalId && catalogue.Sha256 == document.Sha256 &&
                        (catalogue.Version == document.Version || catalogue.Version.StartsWith(versionPrefix, StringComparison.Ordinal)))
                    {
                        if (document.CollectedAt.UtcDateTime > catalogue.CollectedAt)
                        {
                            await ExecuteAsync("UPDATE ingestion.batch SET last_confirmed_at = @CollectedAt WHERE id = @BatchId",
                                new { document.CollectedAt, catalogue.BatchId });
                        }
                        if (senateHearing is not null)
                            await RecordSenateHearingCollectionAsync(catalogue.BatchId);
                        var unchanged = new SnapshotResult(catalogue.BatchId, catalogue.Revision, "unchanged", 0);
                        var currentCapture = document.CollectedAt.UtcDateTime >= catalogue.CollectedAt;
                        return currentCapture || senateHearing is not null
                            ? await CommitResultAsync(unchanged, recordOrigin: currentCapture) : unchanged;
                    }
                    if (document.CollectedAt.UtcDateTime <= catalogue.CollectedAt &&
                        (!publishesAnalysis || catalogue.Sha256 != document.Sha256))
                        return new SnapshotResult(catalogue.BatchId, catalogue.Revision, "superseded", 0);
                }

                if (CanonicalBiographyObservations.IsSource(snapshot.Source))
                    await CanonicalBiographyObservations.ValidateAsync(snapshot, previousCatalogue?.BatchId, connection,
                        transaction, cancellationToken);

                // A catalogue can return to content already seen after an intervening edition.
                document = document with { Version = versionPrefix + (revision + 1).ToString(CultureInfo.InvariantCulture) };
            }
        }
        var introducedDocumentId = await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            """
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                                              published_on, sha256, provider_updated_at)
            VALUES (@Source, @ExternalId, @Version, @Producer, @Title, @Url, @License, @CollectedAt, @PublishedOn,
                    @Sha256, @ProviderUpdatedAt)
            ON CONFLICT (source, external_id, version, sha256) DO NOTHING
            RETURNING id
            """,
            new { snapshot.Source, document.ExternalId, document.Version, document.Producer, document.Title, document.Url,
                document.License, document.CollectedAt, document.PublishedOn, document.Sha256, document.ProviderUpdatedAt },
            transaction, cancellationToken: cancellationToken));
        var documentId = introducedDocumentId ?? await connection.QuerySingleAsync<long>(new CommandDefinition("""
            SELECT id FROM ingestion.document
            WHERE (source, external_id, version, sha256) = (@Source, @ExternalId, @Version, @Sha256)
            """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256 }, transaction,
            cancellationToken: cancellationToken));
        var id = Guid.NewGuid();
        var acceptedRevision = revision + 1;
        var reusedMainDocument = introducedDocumentId is null;
        await ExecuteAsync(
            """
            INSERT INTO ingestion.batch (
                id, source, revision, document_id, contract_version, received, rejected, coverage_start, coverage_end,
                publication_mode, edition_order, publication_scope, provider_revision, nominal_text_scope_complete,
                reused_main_document, jorf_stock_article_base_id)
            VALUES (@id, @Source, @acceptedRevision, @documentId, @ContractVersion, @Received, @Rejected, @CoverageStart, @CoverageEnd,
                    @mode, @EditionOrder, @scope, @ProviderRevision, @nominalTextScopeComplete, @reusedMainDocument,
                    @JorfStockArticleBaseId);

            INSERT INTO ingestion.document_batch_introduction (document_id, batch_id)
            SELECT @documentId, @id WHERE NOT @reusedMainDocument;
            """, new { id, snapshot.Source, acceptedRevision, documentId, ObservationSnapshot.ContractVersion,
                Received = withdrawalsOnly ? 0 : snapshot.Received, Rejected = withdrawalsOnly ? 0 : snapshot.Rejected,
                snapshot.CoverageStart, snapshot.CoverageEnd,
                mode = stockArticles ? "stock_articles" : incremental ? "incremental" : "snapshot",
                snapshot.EditionOrder, scope, snapshot.ProviderRevision, snapshot.JorfStockArticleBaseId,
                nominalTextScopeComplete = !withdrawalsOnly && snapshot.ReplacedNominalTexts is not null,
                reusedMainDocument });

        if (!withdrawalsOnly && snapshot.ReplacedArticles is { Length: > 0 } articles)
        {
            var scopes = articles.Distinct().ToArray();
            await ExecuteAsync(
                """
                INSERT INTO ingestion.nominal_article_scope (batch_id, text_id, article_id, published_on)
                SELECT @id, scope.text_id, scope.article_id, scope.published_on
                FROM unnest(@texts, @articles, @dates::date[]) AS scope(text_id, article_id, published_on)
                """, new { id, texts = scopes.Select(item => item.TextId).ToArray(),
                    articles = scopes.Select(item => item.ArticleId).ToArray(),
                    dates = scopes.Select(item => item.PublishedOn.ToDateTime(TimeOnly.MinValue)).ToArray() });
        }

        if (!withdrawalsOnly && snapshot.ReplacedNominalTexts is { Count: > 0 } nominalTexts)
        {
            var texts = nominalTexts.Distinct().ToArray();
            await ExecuteAsync(
                """
                INSERT INTO ingestion.nominal_text_scope (batch_id, text_id, published_on)
                SELECT @id, scope.text_id, scope.published_on
                FROM unnest(@texts, @dates::date[]) AS scope(text_id, published_on)
                """, new { id, texts = texts.Select(item => item.TextId).ToArray(),
                    dates = texts.Select(item => item.PublishedOn.ToDateTime(TimeOnly.MinValue)).ToArray() });
        }

        if (snapshot.RemovedNominalObjects is { Count: > 0 } removals)
        {
            var objects = removals.Distinct().ToArray();
            var kinds = objects.Select(item => item.Kind switch
            {
                JorfNominalObjectKind.TextStructure => "text_structure",
                JorfNominalObjectKind.TextVersion => "text_version",
                JorfNominalObjectKind.Article => "article",
                _ => throw new InvalidDataException("Type d’objet JORF retiré inconnu.")
            }).ToArray();
            await ExecuteAsync(
                """
                INSERT INTO ingestion.jorf_removed_nominal_object (batch_id, object_kind, object_id)
                SELECT @id, removed.kind, removed.id
                FROM unnest(@kinds, @objects) AS removed(kind, id)
                """, new { id, kinds, objects = objects.Select(item => item.Id).ToArray() });
        }

        var count = withdrawalsOnly ? 0 : await write(connection, transaction, id, previous, cancellationToken);
        if (await DocumentWithdrawnAsync())
            return new SnapshotResult(null, revision, "withdrawn", 0);
        if (analysis is { Publishes: true } && bodacc is null &&
            !(snapshot.Observations.Count == 0 && analysis.AllowsEmptyPublication) &&
            !await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (SELECT FROM ingestion.position_observation WHERE batch_id = @id)
              OR (@allowsPersonOnly AND EXISTS (SELECT FROM ingestion.person_observation WHERE batch_id = @id))
            """, new { id, analysis.AllowsPersonOnly }, transaction,
            cancellationToken: cancellationToken)))
            return new SnapshotResult(null, revision, "withdrawn", 0);
        if (registry)
            await RecordRegistryObservationAsync();
        if (rne)
            await CanonicalRneObservations.RecordAcceptanceAsync(connection, transaction, snapshot, cancellationToken);
        if (scope.Length != 0 && !stagesProposal)
        {
            await ExecuteAsync(
                """
                INSERT INTO ingestion.source_scope (source, scope, revision) VALUES (@Source, @scope, @acceptedRevision)
                ON CONFLICT (source, scope) DO UPDATE SET revision = EXCLUDED.revision;
                SELECT read_model.refresh_scoped_identity_projection(@Source, @scope);
                """, new { snapshot.Source, scope, acceptedRevision });
        }
        await ExecuteAsync("UPDATE ingestion.source SET revision = @acceptedRevision WHERE key = @Source",
            new { snapshot.Source, acceptedRevision });

        // A private Responses proposal stays in ingestion.
        if (!stagesProposal)
            await PostgreSqlOutbox.RecordAsync(connection, transaction,
                ObservationBatchAccepted.Create(id, snapshot.Source, acceptedRevision), cancellationToken);
        if (senateHearing is not null)
            await RecordSenateHearingCollectionAsync(id);
        var accepted = await CommitResultAsync(new SnapshotResult(id, acceptedRevision, "accepted", count));
        if (accepted.Outcome == "superseded")
            return accepted;
        Telemetry.Records.Add(count, new KeyValuePair<string, object?>("source", snapshot.Source),
            new KeyValuePair<string, object?>("outcome", "accepted"));
        Telemetry.Records.Add(snapshot.Rejected, new KeyValuePair<string, object?>("source", snapshot.Source),
            new KeyValuePair<string, object?>("outcome", "rejected"));
        return accepted;
    }

    private static async Task<int> WriteObservationsAsync(ObservationSnapshot snapshot, NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid id, IReadOnlyList<Coverage> previous, CancellationToken token)
    {
        if (CanonicalBiographyObservations.IsSource(snapshot.Source))
            snapshot = await CanonicalBiographyObservations.ReconcileAsync(snapshot,
                previous.FirstOrDefault()?.BatchId, connection, transaction, token);

        var incoming = snapshot.Observations
            .Where(observation => snapshot.Source != SenatConnector.Source || observation.Evidence.IsPublic)
            .GroupBy(ObservationStaging.Kind)
            .ToDictionary(group => group.Key, group => group.Count());
        if (snapshot.Source == SenatConnector.Source)
            incoming["position"] = snapshot.Observations.OfType<PositionObservation>()
                .Count(position => position.Evidence.IsPublic && position.PositionKind == "parliamentary_mandate");

        var assembly = snapshot.Source == AssembleeConnector.Source;
        if (assembly)
        {
            incoming["parliamentary_actor"] = snapshot.Observations.OfType<PersonObservation>().Count(person =>
                person.SourceEntityId.StartsWith("assemblee:person:", StringComparison.Ordinal));
            incoming["parliamentary_mandate"] = snapshot.Observations.OfType<PositionObservation>()
                .Count(position => position.PositionKind == "parliamentary_mandate");
            incoming["parliamentary_collaboration"] = snapshot.Observations.OfType<PositionObservation>()
                .Count(position => position.PositionKind == "parliamentary_collaboration");
        }
        ValidateCoverage(snapshot, previous, incoming);

        var sourceDocuments = snapshot.Observations.Where(observation => observation.Evidence.Document is not null).ToArray();
        if (snapshot.Source == BercyBiographyConnector.Source)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO ingestion.withdrawal (source, scope, external_id)
                SELECT @Source, 'document', 'publication:' || registered.publication_key
                FROM ingestion.bercy_publication_permalink AS registered
                JOIN ingestion.withdrawal AS withdrawn ON withdrawn.source = @Source AND withdrawn.scope = 'document'
                   AND withdrawn.external_id = 'permalink:' || registered.permalink_key
                ON CONFLICT DO NOTHING
                """, new { snapshot.Source }, transaction, cancellationToken: token));
        }

        var observations = sourceDocuments.Length == 0 ? snapshot.Observations :
            snapshot.Observations.Select(observation => IncludeSourceWithdrawalKeys(observation, snapshot.Source)).ToArray();
        await connection.ExecuteAsync(new CommandDefinition(ObservationStaging.Create, transaction: transaction, cancellationToken: token));
        await ObservationStaging.CopyAsync(connection, observations, token);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
            SELECT @id, kind, observed FROM unnest(@kinds, @counts) AS coverage(kind, observed)
            """, new { id, kinds = incoming.Keys.ToArray(), counts = incoming.Values.ToArray() },
            transaction, cancellationToken: token));
        if (assembly)
            await connection.ExecuteAsync(new CommandDefinition(ObservationStaging.RecordStagedCollaborationWithdrawals,
                new { snapshot.Source }, transaction, cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition(ObservationStaging.SuppressWithdrawn, new { snapshot.Source },
            transaction, cancellationToken: token));
        if (snapshot.Source == JorfConnector.Source &&
            (snapshot.CoverageStart is not null || snapshot.JorfStockArticleBaseId is not null))
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE observation_stage SET suppressed = true
                WHERE NOT suppressed AND ingestion.jorf_stock_observation_is_withdrawn(@Version, @Sha256, observed_on)
                """, new { snapshot.Document.Version, snapshot.Document.Sha256 }, transaction, cancellationToken: token));
        }
        if (snapshot.Source == JorfAttributionObservations.Source)
        {
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE observation_stage SET suppressed = true
                WHERE NOT suppressed AND ingestion.jorf_holder_attestation_is_withdrawn(
                    text_id, article_id, @EditionOrder, @Version, @Sha256, observed_on)
                """, new { snapshot.EditionOrder, snapshot.Document.Version, snapshot.Document.Sha256 },
                transaction, cancellationToken: token));
        }
        var classifiedPositions = observations.OfType<PositionObservation>()
            .Where(position => position.PositionTypeLabel is not null).ToArray();
        if (classifiedPositions.Length > 0)
            await PositionTypeCatalog.ResolveStagedAsync(connection, transaction, classifiedPositions, token);
        var count = await connection.QuerySingleAsync<int>(new CommandDefinition(ObservationStaging.Persist,
            new { id }, transaction, commandTimeout: 120, cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition(ObservationStaging.PersistWithdrawalKeys,
            transaction: transaction, commandTimeout: 120, cancellationToken: token));
        if (sourceDocuments.Length > 0)
            await WriteSourceDocumentsAsync(connection, transaction, id, snapshot.Source, sourceDocuments, token);
        if (DocumentaryReviewStaging.IsSource(snapshot.Source))
            await DocumentaryReviewStaging.PersistAsync(snapshot, connection, transaction, id, token);
        return count;
    }

    private static Observation IncludeSourceWithdrawalKeys(Observation observation, string source)
    {
        var evidence = observation.Evidence;
        if (evidence.Document is not { } document)
            return observation;

        IEnumerable<ObservationWithdrawalKey> keys =
            [.. evidence.WithdrawalKeys ?? [], new("document", document.ExternalId), new("document", document.Url)];
        if (source == BercyBiographyConnector.Source)
            keys = keys.Append(new("document", "publication:" + BercyBiographyConnector.PublicationKey(document.ExternalId)));

        return observation with
        {
            Evidence = evidence with { WithdrawalKeys = keys.Distinct().ToArray() }
        };
    }

    private static async Task WriteSourceDocumentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        string source, Observation[] observations, CancellationToken token)
    {
        var links = observations.Select(observation => new { Key = observation.Evidence.ExternalId, Document = observation.Evidence.Document! }).ToArray();
        var documents = links.Select(link => link.Document).GroupBy(document => (document.ExternalId, document.Version, document.Sha256))
            .Select(group =>
            {
                if (group.Select(document => (document.Url, document.Producer, document.Title, document.License, document.PublishedOn)).Distinct().Skip(1).Any())
                    throw new InvalidDataException("Des métadonnées divergent pour une même version de document source.");
                return group.First();
            }).ToArray();

        await connection.ExecuteAsync(new CommandDefinition("""
            WITH introduced AS (
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                                                  published_on, sha256, provider_updated_at)
                SELECT @source, document.* FROM unnest(@keys, @versions, @producers, @titles, @urls, @licenses,
                    @collectedDates::timestamptz[], @publicationDates::date[], @hashes, @updateDates::timestamptz[]) AS document
                ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                RETURNING id
            )
            INSERT INTO ingestion.document_batch_introduction (document_id, batch_id)
            SELECT id, @batchId FROM introduced;

            INSERT INTO ingestion.observation_document (observation_id, document_id)
            SELECT observation.id, document.id
            FROM unnest(@observationKeys, @linkKeys, @linkVersions, @linkHashes) AS link(observation_key, document_key, version, sha256)
            JOIN ingestion.observation AS observation ON observation.batch_id = @batchId AND observation.external_id = link.observation_key
            JOIN ingestion.document AS document ON (document.source, document.external_id, document.version, document.sha256)
                = (@source, link.document_key, link.version, link.sha256);
            """, new
        {
            source, batchId,
            keys = documents.Select(document => document.ExternalId).ToArray(),
            versions = documents.Select(document => document.Version).ToArray(),
            producers = documents.Select(document => document.Producer).ToArray(),
            titles = documents.Select(document => document.Title).ToArray(),
            urls = documents.Select(document => document.Url).ToArray(),
            licenses = documents.Select(document => document.License).ToArray(),
            collectedDates = documents.Select(document => document.CollectedAt.UtcDateTime).ToArray(),
            publicationDates = documents.Select(document => document.PublishedOn?.ToDateTime(TimeOnly.MinValue)).ToArray(),
            hashes = documents.Select(document => document.Sha256).ToArray(),
            updateDates = documents.Select(document => document.ProviderUpdatedAt?.UtcDateTime).ToArray(),
            observationKeys = links.Select(link => link.Key).ToArray(),
            linkKeys = links.Select(link => link.Document.ExternalId).ToArray(),
            linkVersions = links.Select(link => link.Document.Version).ToArray(),
            linkHashes = links.Select(link => link.Document.Sha256).ToArray()
        }, transaction, cancellationToken: token));
    }

    internal sealed record JorfStockBase(Guid Id, long Revision, DateTime? EditionOrder, string ExternalId, string Url,
        string Sha256, string Version, DateOnly? PublishedOn, DateOnly? CoverageStart, DateOnly? CoverageEnd, bool Withdrawn);

    internal static Task<JorfStockBase?> ReadJorfStockBaseAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, CancellationToken token) =>
        connection.QuerySingleOrDefaultAsync<JorfStockBase>(new CommandDefinition("""
            SELECT batch.id, batch.revision, batch.edition_order AS EditionOrder, document.external_id AS ExternalId,
                   document.url, document.sha256, document.version, document.published_on AS PublishedOn,
                   batch.coverage_start AS CoverageStart, batch.coverage_end AS CoverageEnd,
                   EXISTS (SELECT FROM ingestion.withdrawn_document AS withdrawn WHERE withdrawn.id = document.id) AS Withdrawn
            FROM ingestion.batch AS batch
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE batch.source = 'jorf' AND batch.publication_mode = 'snapshot' AND batch.publication_scope = ''
            ORDER BY batch.revision DESC LIMIT 1
            """, transaction: transaction, cancellationToken: token));

    internal static string JorfStockSelectionHash(IEnumerable<string> articleIds) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(',', articleIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))));

    internal static bool TryReadJorfStockEdition(JorfStockBase stockBase, out JorfStockEdition edition)
    {
        edition = default;
        if (!stockBase.Url.StartsWith(JorfConnector.ExportBaseUrl, StringComparison.Ordinal))
            return false;
        var filename = stockBase.Url[JorfConnector.ExportBaseUrl.Length..];
        if (stockBase.ExternalId != filename || !JorfConnector.TryStockEditionOrder(filename, out var order)
            || order != stockBase.EditionOrder || stockBase.CoverageStart != new DateOnly(1990, 1, 1)
            || stockBase.CoverageEnd != DateOnly.FromDateTime(order) || stockBase.PublishedOn != stockBase.CoverageEnd
            || JorfMappingRevision(stockBase.Version) <= 0)
            return false;

        var selector = order.Year == 1990 ? "1990" : FormattableString.Invariant($"1990-{order.Year}");
        if (stockBase.Version.Split(':') is not ["rules", _, "stock", var years] || years != selector)
            return false;

        edition = new JorfStockEdition(filename, order);
        return true;
    }

    internal static async Task<string?> ValidateJorfStockArticlesAsync(ObservationSnapshot snapshot,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        // The archive can have deterministic proofs before the selected analyses finish.
        var result = await ValidateJorfStockArticleBatchAsync(snapshot, connection, transaction, token, requireHistoricalKeys: false);
        return result is { Outcome: not "unchanged" } ? result.Outcome : null;
    }

    private static async Task<SnapshotResult?> ValidateJorfStockArticleBatchAsync(ObservationSnapshot snapshot,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token, bool requireHistoricalKeys = true)
    {
        var document = snapshot.Document;
        var fields = document.Version.Split(':');
        var decisions = snapshot.Observations.OfType<NominalDecisionObservation>().ToArray();
        var people = snapshot.Observations.OfType<PersonObservation>().ToArray();
        var protectedArticles = snapshot.JorfStockArticlesRequiringHistoricalKeys ?? [];
        if (snapshot.Source != JorfConnector.Source || !string.IsNullOrEmpty(snapshot.PublicationScope)
            || snapshot.JorfStockArticleBaseId is not { } baseId || baseId == Guid.Empty
            || snapshot.EditionOrder is not { Kind: DateTimeKind.Unspecified } editionOrder
            || snapshot.CoverageStart is not null || snapshot.CoverageEnd is not null || snapshot.MinimumCoverage.Count != 0
            || snapshot.ReplacedNominalTexts is not null || snapshot.RemovedNominalObjects is not null
            || snapshot.ReplacedArticles is not { Length: > 0 } articles
            || articles.Select(article => article.ArticleId).Distinct(StringComparer.Ordinal).Count() != articles.Length
            || articles.Any(article => !Regex.IsMatch(article.TextId, @"\AJORFTEXT[0-9]{12}\z")
                || !Regex.IsMatch(article.ArticleId, @"\AJORFARTI[0-9]{12}\z"))
            || fields is not ["rules", _, "stock", _, "articles", _, _]
            || fields[5] != baseId.ToString("D") || fields[6] != JorfStockSelectionHash(articles.Select(article => article.ArticleId))
            || snapshot.Observations.Count != people.Length + decisions.Length)
        {
            throw new InvalidDataException("Le périmètre de réinterprétation du stock JORF est invalide.");
        }

        var scopes = articles.ToHashSet();
        var personKeys = people.Select(person => person.SourceEntityId).ToHashSet(StringComparer.Ordinal);
        if (personKeys.Count != people.Length || !personKeys.SetEquals(decisions.Select(decision => decision.PersonKey))
            || decisions.Any(decision => !scopes.Contains(new(decision.TextId, decision.ArticleId, decision.PublishedOn)))
            || protectedArticles.Except(articles.Select(article => article.ArticleId), StringComparer.Ordinal).Any())
        {
            throw new InvalidDataException("Les observations JORF ne correspondent pas aux articles sélectionnés.");
        }

        var baseline = await ReadJorfStockBaseAsync(connection, transaction, token);
        if (baseline?.Id != baseId)
            return new SnapshotResult(null, 0, "superseded", 0);

        var baseFields = baseline.Version.Split(':');
        var mapping = JorfMappingRevision(document.Version);
        if (!TryReadJorfStockEdition(baseline, out _) || fields[3] != baseFields[3]
            || (baseline.ExternalId, baseline.Url, baseline.Sha256, baseline.PublishedOn, baseline.EditionOrder)
                != (document.ExternalId, document.Url, document.Sha256, document.PublishedOn, editionOrder)
            || baseline.CoverageStart is not { } start || baseline.CoverageEnd is not { } end
            || articles.Any(article => article.PublishedOn < start || article.PublishedOn > end))
        {
            throw new InvalidDataException("La sélection JORF ne correspond pas au stock officiel épinglé.");
        }
        if (mapping <= JorfMappingRevision(baseline.Version))
            return new SnapshotResult(null, 0, "superseded", 0);
        if (baseline.Withdrawn)
            return new SnapshotResult(null, 0, "withdrawn", 0);

        var status = await connection.QuerySingleAsync<JorfStockArticleStatus>(new CommandDefinition("""
            WITH selected AS (
                SELECT * FROM unnest(@texts, @articles, @dates::date[]) AS article(text_id, article_id, published_on)
            ), matching_patch AS (
                SELECT batch.id, batch.revision
                FROM ingestion.batch AS batch
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE batch.publication_mode = 'stock_articles' AND batch.jorf_stock_article_base_id = @baseId
                  AND document.version = @Version
            )
            SELECT EXISTS (
                       SELECT FROM selected
                       JOIN ingestion.nominal_decision_observation AS original ON original.batch_id = @baseId
                           AND original.article_id = selected.article_id
                       WHERE (original.text_id, original.published_on) <> (selected.text_id, selected.published_on)
                       UNION ALL
                       SELECT FROM selected
                       JOIN ingestion.nominal_article_scope AS previous USING (article_id)
                       JOIN ingestion.batch AS patch ON patch.id = previous.batch_id
                       WHERE patch.publication_mode = 'stock_articles' AND patch.jorf_stock_article_base_id = @baseId
                         AND (previous.text_id, previous.published_on) <> (selected.text_id, selected.published_on)
                       UNION ALL
                       SELECT FROM matching_patch
                       WHERE EXISTS (
                           SELECT text_id, article_id, published_on FROM selected
                           EXCEPT
                           SELECT text_id, article_id, published_on FROM ingestion.nominal_article_scope
                           WHERE batch_id = matching_patch.id
                       )
                   ) AS ScopeConflict,
                   EXISTS (
                       SELECT FROM selected
                       WHERE ingestion.jorf_article_has_later_daily_update(text_id, article_id, @editionOrder)
                   ) AS OfficialUpdate,
                   EXISTS (
                       SELECT FROM selected
                       WHERE ingestion.jorf_nominal_proof_is_removed(text_id, ARRAY[article_id], @editionOrder)
                          OR ingestion.jorf_stock_observation_is_withdrawn(@Version, @Sha256, published_on)
                          OR EXISTS (SELECT FROM ingestion.withdrawal
                                      WHERE source = 'jorf' AND scope = 'document' AND external_id IN (text_id, article_id))
                   ) AS ArticleWithdrawn,
                   EXISTS (
                       SELECT FROM selected
                       JOIN ingestion.nominal_article_scope AS article USING (text_id, article_id)
                       JOIN ingestion.batch AS batch ON batch.id = article.batch_id
                       JOIN ingestion.document AS document ON document.id = batch.document_id
                       WHERE batch.publication_mode = 'stock_articles' AND batch.jorf_stock_article_base_id = @baseId
                         AND document.version <> @Version
                         AND substring(document.version FROM '^rules:([0-9]{1,9}):stock:')::integer >= @mapping
                   ) AS MappingConflict,
                   (SELECT id FROM matching_patch) AS BatchId,
                   (SELECT revision FROM matching_patch) AS Revision
            """, new { baseId, editionOrder, mapping, document.Version, document.Sha256,
                texts = articles.Select(article => article.TextId).ToArray(),
                articles = articles.Select(article => article.ArticleId).ToArray(),
                dates = articles.Select(article => article.PublishedOn.ToDateTime(TimeOnly.MinValue)).ToArray() },
            transaction, cancellationToken: token));
        if (status.ScopeConflict)
            throw new InvalidDataException("Les preuves stockées divergent du périmètre de la sélection JORF.");
        if (status.OfficialUpdate || status.MappingConflict)
            return new SnapshotResult(null, 0, "superseded", 0);
        if (status.ArticleWithdrawn)
            return new SnapshotResult(null, 0, "withdrawn", 0);
        if (status.BatchId is { } batchId && status.Revision is { } revision)
            return new SnapshotResult(batchId, revision, "unchanged", 0);
        if (requireHistoricalKeys && (decisions.Length > 0 || protectedArticles.Length > 0) &&
            !await PreservesJorfStockObservationKeysAsync(connection, transaction, baseId, decisions, people, protectedArticles, token))
        {
            return new SnapshotResult(null, 0, "preserved-current-edition", 0);
        }
        return null;
    }

    private sealed record JorfStockArticleStatus(bool ScopeConflict, bool OfficialUpdate, bool ArticleWithdrawn,
        bool MappingConflict, Guid? BatchId, long? Revision);

    private static Task<bool> PreservesJorfStockObservationKeysAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid baseId, NominalDecisionObservation[] decisions, PersonObservation[] people,
        string[] protectedArticles, CancellationToken token)
    {
        var peopleByKey = people.ToDictionary(person => person.SourceEntityId, person => person.Evidence, StringComparer.Ordinal);
        var subjects = decisions.Select(decision => peopleByKey[decision.PersonKey]).ToArray();
        var articles = decisions.Select(decision => decision.ArticleId).ToArray();
        var checkedArticles = articles.Concat(protectedArticles).Distinct(StringComparer.Ordinal).ToArray();
        // Historical proofs may already be hidden. Their keys still address any replacement of the same proof.
        return connection.QuerySingleAsync<bool>(new CommandDefinition("""
            WITH incoming AS (
                SELECT * FROM unnest(@articles, @decisionIds, @decisionRecords, @personIds, @personRecords)
                    AS proof(article_id, decision_id, decision_record, person_id, person_record)
            ), historical_batches AS (
                SELECT @baseId AS id
                UNION ALL
                SELECT batch.id FROM ingestion.batch AS batch
                WHERE batch.publication_mode = 'stock_articles' AND batch.jorf_stock_article_base_id = @baseId
            )
            SELECT NOT EXISTS (
                SELECT FROM historical_batches
                JOIN ingestion.nominal_decision_observation AS historical ON historical.batch_id = historical_batches.id
                JOIN ingestion.observation AS decision ON decision.id = historical.observation_id
                JOIN ingestion.person_observation AS subject ON (subject.batch_id, subject.source_entity_id)
                    = (historical.batch_id, historical.person_key)
                JOIN ingestion.observation AS person ON person.id = subject.observation_id
                WHERE historical.article_id = ANY(@checkedArticles)
                  AND NOT EXISTS (
                      SELECT FROM incoming
                      WHERE (article_id, decision_id, decision_record, person_id, person_record)
                          = (historical.article_id, decision.external_id, decision.source_record_id,
                             person.external_id, person.source_record_id)
                  )
            );
            """, new
        {
            baseId, articles, checkedArticles,
            decisionIds = decisions.Select(decision => decision.Evidence.ExternalId).ToArray(),
            decisionRecords = decisions.Select(decision => decision.Evidence.SourceRecordId ?? decision.Evidence.ExternalId).ToArray(),
            personIds = subjects.Select(subject => subject.ExternalId).ToArray(),
            personRecords = subjects.Select(subject => subject.SourceRecordId ?? subject.ExternalId).ToArray()
        }, transaction, cancellationToken: token));
    }

    private static async Task<bool> ValidateIncrementalAsync(ObservationSnapshot snapshot, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.validate.incremental");
        var scopes = snapshot.ReplacedArticles!.ToHashSet();
        if (snapshot.EditionOrder is not { Kind: DateTimeKind.Unspecified } editionOrder
            || snapshot.CoverageStart is not null || snapshot.CoverageEnd is not null
            || snapshot.Observations.Any(observation => observation is not (PersonObservation or NominalDecisionObservation))
            || snapshot.Observations.OfType<NominalDecisionObservation>()
                .Any(decision => !scopes.Contains(new NominalArticleScope(
                    decision.TextId, decision.ArticleId, decision.PublishedOn))))
        {
            throw new InvalidDataException("Le périmètre de l’archive incrémentale ne correspond pas à ses observations.");
        }

        var status = await connection.QuerySingleAsync<IncrementalStatus>(new CommandDefinition(
            """
            SELECT (SELECT edition_order FROM ingestion.batch
                    WHERE source = @Source AND publication_mode = 'snapshot' AND publication_scope = ''
                    ORDER BY revision DESC LIMIT 1) AS StockOrder,
                   EXISTS (SELECT FROM ingestion.batch AS batch
                           JOIN ingestion.document AS publisher ON publisher.id = batch.document_id
                           WHERE batch.source = @Source AND batch.publication_mode = 'incremental'
                             AND batch.publication_scope = ''
                             AND batch.edition_order = @editionOrder
                             AND (publisher.external_id, publisher.sha256) <> (@ExternalId, @Sha256)) AS EditionConflict,
                   (SELECT max(substring(publisher.version FROM '^rules:([0-9]{1,9}):daily$')::integer)
                    FROM ingestion.batch AS batch
                    JOIN ingestion.document AS publisher ON publisher.id = batch.document_id
                    WHERE batch.source = @Source AND batch.publication_mode = 'incremental'
                      AND batch.publication_scope = ''
                      AND batch.edition_order = @editionOrder) AS AcceptedMappingRevision
            """, new { snapshot.Source, editionOrder, snapshot.Document.ExternalId, snapshot.Document.Sha256 },
            transaction, cancellationToken: cancellationToken));
        if (status.StockOrder is null)
        {
            throw new InvalidDataException("L’archive incrémentale doit suivre un stock officiel accepté.");
        }

        if (status.EditionConflict)
        {
            throw new InvalidDataException("Le contenu de l’archive ne correspond plus à l’édition déjà acceptée.");
        }

        if (status.AcceptedMappingRevision is { } accepted && JorfMappingRevision(snapshot.Document.Version) < accepted)
            throw new InvalidDataException("L’édition quotidienne a déjà été collectée par une version plus récente du lecteur JORF.");

        return editionOrder > status.StockOrder.Value;
    }

    private static async Task<IReadOnlyList<Coverage>> ValidateSnapshotAsync(ObservationSnapshot snapshot, string scope, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.validate");
        var previous = (await connection.QueryAsync<Coverage>(new CommandDefinition(
            """
            WITH previous AS (
                SELECT id, revision, document_id, coverage_start, coverage_end, edition_order, last_confirmed_at
                FROM ingestion.batch
                WHERE source = @Source AND publication_mode = 'snapshot' AND publication_scope = @scope
                ORDER BY revision DESC LIMIT 1
            )
            SELECT batch.id AS BatchId, batch.revision,
                   coalesce(batch.last_confirmed_at, document.collected_at) AT TIME ZONE 'UTC' AS CollectedAt,
                   document.published_on AS PublishedOn,
                   document.provider_updated_at AT TIME ZONE 'UTC' AS ProviderUpdatedAt,
                   document.sha256, document.external_id AS ExternalId, document.version,
                   batch.coverage_start AS CoverageStart, batch.coverage_end AS CoverageEnd,
                   batch.edition_order AS EditionOrder,
                   coverage.kind, coalesce(coverage.observed, 0) AS observed
            FROM previous AS batch
            JOIN ingestion.document AS document ON document.id = batch.document_id
            LEFT JOIN ingestion.batch_coverage AS coverage ON coverage.batch_id = batch.id
            """, new { snapshot.Source, scope }, transaction, cancellationToken: cancellationToken))).AsList();

        if (previous.FirstOrDefault() is { } current)
        {
            var incoming = snapshot.Document;
            if (snapshot.Source == CadaConnector.Source)
            {
                await ValidateAdministrativeDocumentAsync(snapshot, scope, connection, transaction, cancellationToken);
                return previous;
            }

            if (snapshot.Source == RecusalArchiveObservations.Source)
            {
                await ValidateRecusalArchiveReplacementAsync(snapshot, current, connection, transaction, cancellationToken);
                return previous;
            }

            if (current.CoverageStart is { } start &&
                (!(snapshot.CoverageStart <= start) || !(snapshot.CoverageEnd >= current.CoverageEnd)))
            {
                throw new InvalidDataException("La photographie ne couvre pas toute la fenêtre déjà validée.");
            }

            // These sources track corrections to the same page in collection order.
            if (snapshot.Source is not (AssembleeHearingConnector.Source or EmployerAffiliationConnector.Source)
                && current.PublishedOn is { } publishedOn &&
                (incoming.PublishedOn is null || incoming.PublishedOn < publishedOn))
            {
                throw new InvalidDataException("La photographie est antérieure à la dernière version validée.");
            }

            var jorfStock = snapshot.Source is JorfConnector.Source or JorfAttributionObservations.Source;
            if (jorfStock && snapshot.EditionOrder < current.EditionOrder)
                throw new InvalidDataException("Le stock JORF est antérieur à la dernière version validée.");

            if ((jorfStock && JorfMappingRevision(incoming.Version) < JorfMappingRevision(current.Version)) ||
                (snapshot.Source == LobbyingConnector.Source && LobbyingMappingRevision(incoming.Version) < LobbyingMappingRevision(current.Version)))
                throw new InvalidDataException("La dernière édition a été collectée par une version plus récente du lecteur.");

            var incomingProviderTime = incoming.ProviderUpdatedAt?.UtcDateTime;
            var stockAdvanced = jorfStock && snapshot.EditionOrder > current.EditionOrder;
            var broadensSameStock = jorfStock && current.Sha256 == incoming.Sha256 &&
                (snapshot.CoverageStart < current.CoverageStart || snapshot.CoverageEnd > current.CoverageEnd) &&
                (current.ProviderUpdatedAt is null || incomingProviderTime >= current.ProviderUpdatedAt);
            var remapsSameEdition = RemapsSameEdition(snapshot, current) &&
                (snapshot.Source == LobbyingConnector.Source || current.ProviderUpdatedAt is null
                    || incomingProviderTime >= current.ProviderUpdatedAt);
            var providerAdvanced = incomingProviderTime is { } updated &&
                (current.ProviderUpdatedAt is null || updated > current.ProviderUpdatedAt);
            var laterEvidenceCheck = snapshot.Source is EntrepriseConnector.Source or CanonicalBodaccMandates.Source
                or SenatAgasConnector.Source &&
                incoming.CollectedAt.UtcDateTime > current.CollectedAt;
            if (current.PublishedOn == incoming.PublishedOn && !broadensSameStock && !remapsSameEdition
                && !stockAdvanced && !providerAdvanced && !laterEvidenceCheck && !UsesCollectionOrder(snapshot))
            {
                throw new InvalidDataException("Deux photographies de la même édition ne peuvent pas être ordonnées.");
            }
        }

        return previous;
    }

    private static bool RemapsSameEdition(ObservationSnapshot snapshot, Coverage current) =>
        snapshot.Document.Sha256 == current.Sha256 && snapshot.Document.ExternalId == current.ExternalId
        && snapshot.Document.Version != current.Version && snapshot.CoverageStart == current.CoverageStart
        && snapshot.CoverageEnd == current.CoverageEnd;

    private static int JorfMappingRevision(string version)
    {
        var fields = version.Split(':', 3);
        return fields.Length == 3 && fields[0] == "rules"
            && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var revision) ? revision : 0;
    }

    private static int LobbyingMappingRevision(string version)
    {
        const string marker = ":lobbying-facts-v";
        var start = version.LastIndexOf(marker, StringComparison.Ordinal);
        return start >= 0 && int.TryParse(version.AsSpan(start + marker.Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out var revision) ? revision : 0;
    }

    private static async Task ValidateAdministrativeDocumentAsync(ObservationSnapshot snapshot, string scope,
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var incoming = snapshot.Observations.OfType<AdministrativeDocumentObservation>().Single();
        if ((incoming.UpdatedAt ?? incoming.PublishedAt) is not { } incomingDate)
            return;

        var previousDate = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            """
            SELECT max(coalesce(document.updated_at, document.published_at) COLLATE "C")
            FROM ingestion.administrative_document_observation AS document
            JOIN ingestion.observation AS proof ON proof.id = document.observation_id
            JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
            WHERE batch.source = @Source AND batch.publication_scope = @scope
            """, new { snapshot.Source, scope }, transaction, cancellationToken: token));
        if (previousDate is not null && LatestPossibleDate(incomingDate) < EarliestPossibleDate(previousDate))
            throw new InvalidDataException("La pièce CADA atteste une date antérieure à la version déjà validée.");
    }

    private static DateOnly EarliestPossibleDate(string value) => DateOnly.ParseExact(value.Length switch
    {
        4 => value + "-01-01",
        7 => value + "-01",
        _ => value
    }, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly LatestPossibleDate(string value)
    {
        var date = EarliestPossibleDate(value);
        return value.Length switch
        {
            4 => new DateOnly(date.Year, 12, 31),
            7 => new DateOnly(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month)),
            _ => date
        };
    }

    private static bool UsesCollectionOrder(ObservationSnapshot snapshot) =>
        snapshot.TrackDocumentCorrections ||
        snapshot.Source is EthicsConnector.Source or CadaConnector.Source or HatvpMobilityOpinionObservations.Source
            or AssembleeHearingConnector.Source or EmployerAffiliationConnector.Source ||
        CanonicalBiographyObservations.IsSource(snapshot.Source);

    private static void ValidateCoverage(ObservationSnapshot snapshot, IReadOnlyList<Coverage> previous,
        IReadOnlyDictionary<string, int> incomingCounts)
    {
        var previousCounts = previous.Where(row => row.Kind is not null).ToDictionary(row => row.Kind!, row => row.Observed);
        foreach (var (kind, minimum) in snapshot.MinimumCoverage)
        {
            // Bercy's publication register enforces exact continuity and accounts for withdrawals.
            var previousCount = snapshot.Source == BercyBiographyConnector.Source && kind == "person"
                ? 0 : previousCounts.GetValueOrDefault(kind);
            if (incomingCounts.GetValueOrDefault(kind) < Math.Max(minimum, previousCount * 0.8))
            {
                throw new InvalidDataException($"La couverture de la photographie est anormalement réduite ({kind}).");
            }
        }
    }

    private sealed record ExistingBatch(Guid Id, long Revision, bool CanRecordOrigin);
    private sealed record RegistryWatermark(bool Superseded, bool Conflicting);
    private sealed record IncrementalStatus(DateTime? StockOrder, bool EditionConflict, int? AcceptedMappingRevision);
    private sealed record Coverage(Guid BatchId, long Revision, DateTime CollectedAt, DateOnly? PublishedOn,
        DateTime? ProviderUpdatedAt, string Sha256, string ExternalId,
        string Version, DateOnly? CoverageStart, DateOnly? CoverageEnd, DateTime? EditionOrder,
        string? Kind, int Observed);
}
