using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record SnapshotResult(Guid? BatchId, long Revision, string Outcome, int Observations);

internal enum PrivateAdmission { IndependentFacts, Restriction, Review }

internal sealed partial class SnapshotStore(NpgsqlDataSource dataSource, IConfiguration? configuration = null)
{
    private const int WriteBatchSize = 2_048;

    public async Task<SnapshotResult> AcceptAsync(ObservationSnapshot snapshot, CancellationToken cancellationToken,
        IAsyncEnumerator<ParliamentaryBallot>? ballots = null, IAsyncEnumerator<ParliamentaryAmendment>? amendments = null,
        string scope = "", PublicContracts? contracts = null)
    {
        if (configuration is not null && scope.Length == 0)
            snapshot = snapshot with
            {
                Corrections = [.. snapshot.Corrections.Concat(PositionCorrections.Read(configuration, snapshot.Source, snapshot.Document.Sha256)).Distinct()]
            };
        if (snapshot.Corrections.Length > 0)
            snapshot = snapshot with { TrackDocumentCorrections = true };
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var result = await AcceptAsync(connection, transaction, snapshot, scope, null, cancellationToken, ballots, amendments, contracts);
        if (result.Outcome == "unchanged" && scope.Length == 0 && !snapshot.ReviewOnly)
        {
            // A successful collection confirms this exact edition. Replaying a
            // stored receipt cannot advance its clock or create another event.
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.batch SET last_confirmed_at = @CollectedAt
                WHERE id = @BatchId AND greatest(accepted_at, last_confirmed_at) < @CollectedAt
                """, new { result.BatchId, snapshot.Document.CollectedAt }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
        }
        else if (result.Outcome == "accepted")
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, string scope, long? correctedRevision, CancellationToken cancellationToken,
        IAsyncEnumerator<ParliamentaryBallot>? ballots = null, IAsyncEnumerator<ParliamentaryAmendment>? amendments = null,
        PublicContracts? contracts = null, PrivateAdmission? privateAdmission = null,
        OrganizationFiling? filing = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.Source);
        var streamed = ballots is not null || amendments is not null || contracts is not null;
        PositionHistory.Validate(snapshot, scope, streamed);
        if (privateAdmission != PrivateAdmission.Review && snapshot.Observations.Any(o => o is DocumentaryReviewObservation))
            throw new InvalidDataException("Une proposition documentaire exige une admission en revue interne.");
        var overlapping = snapshot.Overlapping;
        if (overlapping && (string.IsNullOrWhiteSpace(scope) || streamed || snapshot.ReviewOnly ||
            privateAdmission is not null || correctedRevision is not null ||
            snapshot.Observations.Any(o => !o.Evidence.IsPublic || o.Evidence.Capture is not null)))
            throw new InvalidDataException("Une édition chevauchante exige une portée et des observations publiques sans capture.");

        using var activity = Telemetry.Activities.StartActivity("canonical.import");
        CommandDefinition Command(string sql, object parameters) =>
            new(sql, parameters, transaction, cancellationToken: cancellationToken);

        var revision = await LockSourceAsync(connection, transaction, snapshot.Source, cancellationToken);

        var nextRevision = revision + 1;
        var document = snapshot.Document;
        var readMapping = scope.Length == 0 ? SourceCatalog.Find(snapshot.Source)?.ReadMappingRevision : null;
        var isCapture = scope.Length != 0 && amendments is null && contracts is null && !overlapping;
        if (isCapture && filing is null)
            document = document with { Version = FormattableString.Invariant($"{document.Version}:capture:{nextRevision}") };

        // The adapter verifies private access in this transaction. A restriction can only carry a decision, never facts.
        var mode = privateAdmission switch
        {
            null when overlapping => "overlapping",
            null => "snapshot",
            PrivateAdmission.Restriction when isCapture && ballots is null &&
                snapshot is { ReviewOnly: true, Received: 1, Rejected: 0, Observations.Count: 0 } => "restriction",
            PrivateAdmission.IndependentFacts when isCapture && ballots is null && !snapshot.ReviewOnly &&
                snapshot.Observations.Count > 0 && snapshot.Observations.All(o => !o.Evidence.IsPublic) => "private_facts",
            PrivateAdmission.Review when isCapture && !streamed && snapshot.Observations.All(o =>
                o is DocumentaryReviewObservation && !o.Evidence.IsPublic) => "private_facts",
            _ => throw new InvalidDataException("La décision de droits ne correspond pas à la capture privée.")
        };
        var aliases = SnapshotDocuments.WithdrawalKeys(document);

        async Task<bool> DocumentWithdrawnAsync()
        {
            if (privateAdmission == PrivateAdmission.Restriction)
                return false;
            var (withdrawn, changed) = await connection.QuerySingleAsync<(bool, bool)>(Command("""
                SELECT ingestion.edition_is_withdrawn(@Source, @ExternalId, @Version, @Sha256, @Url, @aliases), EXISTS (
                    SELECT FROM ingestion.document
                    WHERE (source, external_id, version, sha256) = (@Source, @ExternalId, @Version, @Sha256)
                      AND (withdrawal_aliases <> @aliases OR public_key IS DISTINCT FROM @PublicKey)
                )
                """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256, document.Url, document.PublicKey, aliases }));
            if (changed)
                throw new InvalidDataException("Les clés de retrait ont changé pour une même édition.");
            return withdrawn;
        }

        if (await DocumentWithdrawnAsync())
            return new SnapshotResult(null, revision, "withdrawn", 0);

        // A second reading can add evidence to the same public edition, never
        // replace it. Identical withdrawal keys keep both readings revocable together.
        if (snapshot.SupplementOf is { } original && (!overlapping ||
            !await connection.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (
                    SELECT FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    LEFT JOIN ingestion.document target
                      ON (target.source, target.external_id, target.version, target.sha256)
                       = (d.source, d.external_id, @Version, d.sha256)
                    WHERE b.id = @original AND b.source = @Source AND b.publication_mode = 'overlapping'
                      AND b.publication_scope <> @scope AND d.version <> @Version
                      AND (d.external_id, d.sha256, d.producer, d.license) = (@ExternalId, @Sha256, @Producer, @License)
                      AND d.published_on IS NOT DISTINCT FROM CAST(@PublishedOn AS date)
                      AND d.withdrawal_aliases = @aliases
                      AND (target.id IS NULL OR (target.producer, target.license, target.published_on, target.url)
                          IS NOT DISTINCT FROM (d.producer, d.license, d.published_on, d.url))
                      AND ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url)
                        = ingestion.edition_keys(d.source, d.external_id, @Version, d.sha256, @Url)
                )
                """, new
            {
                original,
                aliases,
                snapshot.Source,
                scope,
                document.Version,
                document.ExternalId,
                document.Sha256,
                document.Producer,
                document.License,
                PublishedOn = document.PublishedOn?.ToDateTime(TimeOnly.MinValue),
                document.Url
            }))))
            throw new InvalidDataException("Le complément ne correspond pas à l’édition publique indiquée.");

        var existing = await connection.QuerySingleOrDefaultAsync<SnapshotResult>(Command("""
            SELECT batch.id AS "BatchId", batch.revision AS "Revision", 'unchanged' AS "Outcome", 0 AS "Observations"
            FROM ingestion.document AS document
            JOIN ingestion.snapshot_receipt AS batch ON batch.document_id = document.id
            WHERE document.source = @Source AND document.external_id = @ExternalId
              AND document.sha256 = @Sha256 AND (document.version = @Version
                  OR (@ReviewOnly AND starts_with(document.version, @Version || ':review:'))
                  OR (@TrackDocumentCorrections AND starts_with(document.version, @Version || ':correction:')))
              AND batch.contract_version = @ContractVersion AND batch.publication_scope = @scope
              AND (batch.publication_mode = 'overlapping') = @overlapping
              AND (@versionedMapping OR NOT EXISTS (
                  SELECT FROM ingestion.batch newer
                  WHERE newer.source = batch.source AND newer.publication_scope = batch.publication_scope
                    AND newer.revision > batch.revision
              ))
            """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256, snapshot.ReviewOnly, snapshot.TrackDocumentCorrections, ObservationSnapshot.ContractVersion, scope, versionedMapping = readMapping is not null, overlapping }));
        if (existing is not null)
        {
            if (!snapshot.TrackDocumentCorrections || !await PositionChangedAsync(existing.BatchId!.Value))
                return existing;
            correctedRevision = existing.Revision;
        }

        // A start or end date can change what the same export attests. Compare
        // the normalized statuses, including planned positions kept private.
        async Task<bool> PositionChangedAsync(Guid batchId)
        {
            if (snapshot.Corrections.Length > 0 && await connection.ExecuteScalarAsync<bool>(Command("""
                SELECT NOT EXISTS (
                    SELECT FROM ingestion.position_snapshot WHERE batch_id = @batchId AND corrections @> @corrections::jsonb
                )
                """, new { batchId, corrections = JsonSerializer.Serialize(snapshot.Corrections) })))
                return true;
            if (!snapshot.Observations.Any(o => o is PositionObservation))
                return false;
            var previousPositions = await connection.QueryAsync<(string Id, string Status)>(Command("""
                SELECT o.external_id, p.temporal_status
                FROM ingestion.snapshot_receipt b
                JOIN ingestion.document d ON d.id = b.document_id
                JOIN ingestion.observation o ON o.batch_id = b.id AND o.kind = 'position'
                JOIN ingestion.position_observation p ON p.observation_id = o.id
                WHERE b.id = @batchId AND d.collected_at < @CollectedAt
                  AND (b.last_confirmed_at IS NULL OR b.last_confirmed_at <= @CollectedAt)
                  AND (d.provider_updated_at IS NULL OR d.provider_updated_at <= @ProviderUpdatedAt)
                """, new { batchId, CollectedAt = document.CollectedAt.UtcDateTime, ProviderUpdatedAt = document.ProviderUpdatedAt?.UtcDateTime }));
            var statuses = previousPositions.ToDictionary(p => p.Id, p => p.Status, StringComparer.Ordinal);
            return snapshot.Observations.OfType<PositionObservation>()
                .Any(p => statuses.TryGetValue(p.Evidence.ExternalId, out var former) && former != p.TemporalStatus);
        }

        var previous = (await connection.QueryAsync<PreviousCoverage>(Command("""
            SELECT batch.id AS "BatchId", batch.revision AS "Revision", document.external_id AS "ExternalId",
                   document.version AS "Version", document.sha256 AS "Sha256",
                   document.published_on::timestamp AS "PublishedOn",
                   document.provider_updated_at AT TIME ZONE 'UTC' AS "ProviderUpdatedAt",
                   greatest(document.collected_at, batch.last_confirmed_at) AS "CollectedAt",
                   batch.publication_mode = 'overlapping' AS "Overlapping",
                   coverage.kind AS "Kind", coalesce(coverage.observed, 0) AS "Observed"
            FROM ingestion.snapshot_receipt AS batch
            JOIN ingestion.document AS document ON document.id = batch.document_id
            LEFT JOIN ingestion.batch_coverage AS coverage ON coverage.batch_id = batch.id
            WHERE batch.source = @Source AND batch.publication_scope = @scope
              AND batch.revision = CASE WHEN @scope = '' THEN (
                  SELECT max(revision) FROM ingestion.batch WHERE source = @Source AND publication_scope = ''
              ) ELSE (
                  SELECT revision FROM ingestion.source_scope WHERE (source, scope) = (@Source, @scope)
              ) END
            """, new { snapshot.Source, scope }))).AsList();
        if (previous.Count > 0 && (overlapping || previous[0].Overlapping))
            throw new InvalidDataException("Une édition chevauchante distincte exige sa propre portée.");
        if (privateAdmission is not null && previous.FirstOrDefault()?.Revision != correctedRevision)
            return new SnapshotResult(null, revision, "superseded", 0);

        // Remapping identical bytes must not lower the publisher's last known timestamp.
        int? mappingChange = null;
        if (readMapping is not null && previous.FirstOrDefault() is { } former)
        {
            // The same versioned input can be replayed by another mapping.
            // A later download timestamp cannot revive a superseded payload.
            if (document.Sha256 != former.Sha256 || document.ExternalId != former.ExternalId)
            {
                var superseded = await connection.QueryFirstOrDefaultAsync<SnapshotResult>(Command("""
                    SELECT batch.id AS "BatchId", batch.revision AS "Revision", 'unchanged' AS "Outcome", 0 AS "Observations"
                    FROM ingestion.snapshot_receipt batch JOIN ingestion.document doc ON doc.id = batch.document_id
                    WHERE batch.source = @Source AND batch.publication_scope = @scope AND batch.revision < @Revision
                      AND (doc.external_id, doc.sha256) = (@ExternalId, @Sha256)
                      AND batch.contract_version = @ContractVersion
                    ORDER BY batch.revision DESC LIMIT 1
                    """, new
                {
                    snapshot.Source,
                    scope,
                    former.Revision,
                    document.ExternalId,
                    document.Sha256,
                    ObservationSnapshot.ContractVersion
                }));
                if (superseded is not null)
                    return superseded;
            }

            mappingChange = readMapping(document.Version).CompareTo(readMapping(former.Version));
            if (mappingChange > 0 && RemapsSameEdition(document, former) && former.ProviderUpdatedAt is { } updated &&
                (document.ProviderUpdatedAt is null || document.ProviderUpdatedAt.Value.UtcDateTime < updated))
            {
                document = document with { ProviderUpdatedAt = new DateTimeOffset(updated, TimeSpan.Zero) };
                snapshot = snapshot with { Document = document };
            }
        }

        var counts = new Dictionary<string, int>();
        // A publisher can replace or revoke a document without publishing a new fact.
        // The adapter records the cited objects in this transaction.
        if (snapshot.ChangedDocuments is { } changes)
        {
            if (!overlapping || snapshot.SupplementOf is not null || changes.Count == 0 && snapshot.Observations.Count != 0 ||
                changes.Any(string.IsNullOrWhiteSpace) || changes.Count != snapshot.Received || snapshot.Rejected != 0)
                throw new InvalidDataException("Le relevé des modifications ne correspond pas aux documents reçus.");
            counts.Add("changed_document", changes.Count);
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var observation in snapshot.Observations)
        {
            if (!keys.Add(observation.Evidence.ExternalId))
                throw new InvalidDataException("La même clé d’observation apparaît plusieurs fois dans l’édition.");
            if (observation is OfficialHolderAttestationObservation attestation)
                attestation.Validate(snapshot);

            var kind = Kind(observation);
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            var category = observation switch
            {
                PersonObservation person => person.CoverageKind,
                PositionObservation { TemporalConflict: false } position => position.PositionKind,
                _ => null
            };
            if (category is not null && category != kind && snapshot.MinimumCoverage.ContainsKey(category))
                counts[category] = counts.GetValueOrDefault(category) + 1;
        }
        if (!streamed && EditionError(snapshot, previous, counts, correctedRevision, privateAdmission, filing, mappingChange) is { } error)
        {
            if (correctedRevision is null)
                throw new InvalidDataException(error);
            return new SnapshotResult(null, revision, "rejected", 0);
        }

        // A stale or inconsistent attachment invalidates the proposed edition, never the previous one.
        var captures = snapshot.Observations.Select(o => o.Evidence.Capture).OfType<CapturedStatement>().Distinct().ToArray();
        if (captures.Length > 0 && !await connection.QuerySingleAsync<bool>(Command("""
            WITH locked AS MATERIALIZED (
                SELECT d.id FROM ingestion.document AS d
                WHERE d.id = ANY(@Ids) AND d.source = @Source AND d.analysis_input IS NOT NULL
                ORDER BY d.id FOR SHARE
            )
            SELECT NOT EXISTS (
                SELECT FROM jsonb_array_elements(@Proofs::jsonb) AS p(proof)
                WHERE NOT EXISTS (
                    SELECT FROM locked JOIN ingestion.available_document_reading AS doc USING (id)
                    WHERE doc.id = (proof #>> '{Approval,DocumentId}')::bigint
                      AND doc.sha256 = proof #>> '{Approval,Sha256}'
                      AND doc.input_sha256 = proof #>> '{Approval,InputSha256}'
                      AND doc.analysis_input ->> 'ArchiveSha256' = @Sha256
                      AND doc.analysis_input -> 'Aliases' @> (proof -> 'References')
                      AND NOT EXISTS (
                          SELECT FROM jsonb_array_elements(proof -> 'Citations') AS c(line)
                          WHERE doc.analysis_input -> 'Passages' ->> ((line ->> 'passage')::int - 1)
                              IS DISTINCT FROM line ->> 'citation')
                ))
            """, new
        {
            snapshot.Source,
            document.Sha256,
            Ids = captures.Select(p => p.Approval.DocumentId).Distinct().ToArray(),
            Proofs = JsonSerializer.Serialize(captures)
        })))
            return new SnapshotResult(null, revision, "rejected", 0);

        // A corrected list may return to earlier bytes on the same day. Preserve
        // the document key used for withdrawals and the distinct review receipts.
        if (snapshot.ReviewOnly && previous.FirstOrDefault()?.PublishedOn is { } reviewed &&
            reviewed == document.PublishedOn?.ToDateTime(TimeOnly.MinValue))
            document = document with { Version = FormattableString.Invariant($"{document.Version}:review:{nextRevision}") };

        if (snapshot.TrackDocumentCorrections && await connection.QuerySingleAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.document WHERE
                (source, external_id, version, sha256) = (@Source, @ExternalId, @Version, @Sha256))
            """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256 })))
            document = document with { Version = FormattableString.Invariant($"{document.Version}:correction:{nextRevision}") };

        // A caller can accept several captures, or finish a queue item, in one
        // transaction. The withdrawal check below also sees the keys of rows
        // filtered during insertion. Never commit a batch without its event.
        const string savepoint = "accept_observation_snapshot";
        await transaction.SaveAsync(savepoint, cancellationToken);
        var withdrawals = new WithdrawalRechecks(connection, transaction, cancellationToken);
        await withdrawals.RememberAsync();
        var documents = new SnapshotDocuments(connection, transaction, snapshot.Source, cancellationToken);
        var documentId = await documents.SaveAsync(document, aliases);

        var history = snapshot.RetainPositionHistory || !streamed && PositionHistory.TracksDirectoryEvidence(snapshot, scope)
            ? new PositionHistoryRepository(connection, transaction, cancellationToken) : null;
        var admitted = !snapshot.RetainPositionHistory || previous.Count == 0 ? [] : await history!.ReadAsync(snapshot, previous[0].BatchId, keys);
        if (admitted.Count > 0)
        {
            var retained = await history!.RestoreAsync(admitted);
            snapshot = snapshot with { Observations = [.. snapshot.Observations, .. retained] };
        }
        if (history is not null)
            snapshot = await history.BindWithdrawalsAsync(snapshot, snapshot.Corrections);
        var batchDocument = admitted.Count == 0 ? documentId
            : await history!.ManifestAsync(documentId, nextRevision, admitted.Keys);
        var batchId = Guid.NewGuid();
        await connection.ExecuteAsync(Command("""
            INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected,
                                         publication_scope, publication_mode, native_publication, reference_format)
            VALUES (@BatchId, @Source, @Revision, @DocumentId, @ContractVersion, @Received, @Rejected,
                    @scope, @mode, @nativePublication, @ReferenceFormat);

            INSERT INTO ingestion.source_scope (source, scope, revision)
            SELECT @Source, @scope, @Revision WHERE @scope <> ''
            ON CONFLICT (source, scope) DO UPDATE SET revision = EXCLUDED.revision;

            INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
            SELECT @BatchId, kind, observed
            FROM unnest(@Kinds, @Counts) AS coverage(kind, observed)
            """, new
        {
            BatchId = batchId,
            scope,
            mode,
            nativePublication = overlapping || filing is not null,
            snapshot.Source,
            Revision = nextRevision,
            DocumentId = batchDocument,
            ObservationSnapshot.ContractVersion,
            snapshot.Received,
            snapshot.Rejected,
            snapshot.ReferenceFormat,
            Kinds = counts.Keys.ToArray(),
            Counts = counts.Values.ToArray()
        }));

        int count;
        if (streamed)
        {
            int? received = null;
            var rejectedRows = 0;
            if (contracts is not null)
            {
                (counts["public_contract"], counts["contract_occurrence"], count, received, rejectedRows) =
                    await contracts.WriteAsync(connection, transaction, batchId, scope, previous.FirstOrDefault()?.BatchId, cancellationToken);
            }
            else if (amendments is not null)
            {
                (counts["amendment"], counts["amendment_author"], count) = await ParliamentAmendments.WriteAsync(
                    connection, transaction, batchId, snapshot.Source, amendments, cancellationToken);
            }
            else
            {
                (counts["ballot"], counts["vote"], count) = await ParliamentBallots.WriteAsync(
                    connection, transaction, batchId, snapshot.Source, ballots!, cancellationToken);
            }
            if (EditionError(snapshot, previous, counts, correctedRevision, mappingChange: mappingChange) is { } rejected)
                throw new InvalidDataException(rejected);
            await connection.ExecuteAsync(Command("""
                INSERT INTO ingestion.batch_coverage (batch_id, kind, observed)
                SELECT @batchId, kind, observed FROM unnest(@Kinds, @Counts) AS coverage(kind, observed);
                UPDATE ingestion.batch SET received = received + @Received, rejected = rejected + @rejectedRows WHERE id = @batchId
                """, new { batchId, Kinds = counts.Keys.ToArray(), Counts = counts.Values.ToArray(), Received = received ?? counts.Values.Sum(), rejectedRows }));
        }
        else
        {
            var hasLobbying = counts.ContainsKey("lobbying_exercise") || counts.ContainsKey("lobbying_activity") ||
                counts.ContainsKey("lobbying_client");
            // Optional writers share the same admitted rows and the same atomic receipt.
            var writeObservations = WriteObservationRows;
            if (hasLobbying)
                writeObservations += WriteLobbyingDetails;
            if (counts.ContainsKey("recusal"))
                writeObservations += WriteRecusalDetails;
            writeObservations += CountObserved;

            // Carry every restriction before writing the first dependent fact.
            foreach (var group in snapshot.Observations.Where(item => item.Evidence.CarryWithdrawal is not null)
                .Chunk(WriteBatchSize))
            {
                var rows = JsonSerializer.Serialize(group.Select(item => new
                {
                    external_id = item.Evidence.ExternalId,
                    carry_withdrawal = item.Evidence.CarryWithdrawal,
                    document_aliases = item.Evidence.DocumentAliases
                }));
                await connection.ExecuteAsync(Command(CarryWithdrawalKeys, new { snapshot.Source, Rows = rows }));
            }

            count = 0;
            var ordered = overlapping ? snapshot.WithParticipantProofs() : snapshot.Observations;
            IEnumerable<IReadOnlyList<Observation>> groups = hasLobbying || overlapping
                ? ordered.Chunk(WriteBatchSize)
                : [snapshot.Observations];
            foreach (var group in groups)
            {
                var types = await PositionTypeCatalog.ResolveAsync(connection, transaction,
                    group.OfType<PositionObservation>().Where(IsPublic), cancellationToken);
                var rows = new { BatchId = batchId, snapshot.Source, Rows = SerializeObservations(group, types) };
                if (group.Any(item => item.Evidence.WithdrawalGroup is not null))
                    await connection.ExecuteAsync(Command("""
                        SELECT ingestion.restrict_members(@Source, NULL, CAST(@Rows AS jsonb))
                        WHERE EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @Source AND scope = 'observation')
                        """, rows));
                count += await connection.QuerySingleAsync<int>(Command(writeObservations, rows));
                if (group.Any(item => HasProjectionKey(item) || item.Evidence is { WithdrawalAliases.Length: > 0 } or
                    { DocumentAliases.Length: > 0 } or { WithdrawalGroup: not null } or
                    { WithdrawalMember: not null } or { MemberAliases.Length: > 0 }))
                    await connection.ExecuteAsync(Command(WriteWithdrawalKeys, rows));
                await PersonBirthDates.SaveAsync(connection, transaction, batchId, group, cancellationToken);
            }
        }

        if (isCapture && count != snapshot.Observations.Count && privateAdmission != PrivateAdmission.Review &&
            (privateAdmission != PrivateAdmission.IndependentFacts || count == 0)
            || await DocumentWithdrawnAsync())
        {
            await transaction.RollbackAsync(savepoint, cancellationToken);
            await transaction.ReleaseAsync(savepoint, cancellationToken);
            return new SnapshotResult(null, revision, "withdrawn", 0);
        }

        await OrganizationIdentifiers.SaveAsync(connection, transaction, batchId, snapshot, scope, cancellationToken);
        await OrganizationPresenceStore.SaveAsync(connection, transaction, batchId, snapshot, cancellationToken);
        await LobbyingClientIdentifiers.SaveAsync(connection, transaction, batchId, snapshot, cancellationToken);
        if (snapshot.RegisterCheck is { } check)
            await new LegalUnitProjection(connection, transaction, cancellationToken).RecheckBuyerAsync(check.Siren);

        if (history is not null)
            await history.SaveAsync(batchId, documentId, snapshot.Corrections, admitted.Keys.ToArray());
        if (privateAdmission == PrivateAdmission.Review)
            await DocumentaryReviewStaging.PersistAsync(snapshot, connection, transaction, batchId, cancellationToken);
        await SaveAssignmentsAsync(connection, transaction, batchId, snapshot.AssignmentProofs, cancellationToken);
        await withdrawals.RefreshAsync();
        await connection.ExecuteAsync(Command("UPDATE ingestion.source SET revision = @Revision WHERE key = @Source",
            new { snapshot.Source, Revision = nextRevision }));
        await PostgreSqlOutbox.RecordAsync(connection, transaction,
            ObservationBatchAccepted.Create(batchId, snapshot.Source, nextRevision), cancellationToken);
        await transaction.ReleaseAsync(savepoint, cancellationToken);
        return new SnapshotResult(batchId, nextRevision, "accepted", count);
    }

    internal static Task SaveAssignmentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batch,
        IReadOnlyList<AssignmentProof> proofs, CancellationToken token) =>
        proofs.Count == 0 ? Task.CompletedTask : connection.ExecuteAsync(new CommandDefinition(
            "SELECT ingestion.save_assignment_proofs(@batch, @data::json)",
            new { batch, data = JsonSerializer.Serialize(proofs) }, transaction, cancellationToken: token));

    public async Task WithdrawAsync(string source, string scope, string key, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (scope is not ("document" or "observation"))
            throw new ArgumentOutOfRangeException(nameof(scope));

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (EnrichmentCatalog.Find(source)?.Source is { } catalogue && catalogue != source)
            await LockSourceAsync(connection, transaction, catalogue, token);
        await LockSourceAsync(connection, transaction, source, token);
        var adapter = SourceCatalog.Find(source);
        var alias = scope == "document"
            ? adapter?.DocumentWithdrawalAlias?.Invoke(key)
            : adapter?.ObservationWithdrawalAlias?.Invoke(key);
        string[] keys = alias is null || alias == key ? [key] : [key, alias];
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT set_config('demotrack.fact_origin','withdrawal',true);
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @source, @scope, value FROM unnest(@keys) value ON CONFLICT DO NOTHING;
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT source, 'observation', record_key FROM ingestion.former_record_key
            WHERE @scope = 'observation' AND source = @source AND former_key = @key
            ON CONFLICT DO NOTHING;
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT @source, k.scope, k.external_id
            FROM ingestion.batch b
            JOIN ingestion.observation o ON o.batch_id = b.id AND o.external_id = @key
            JOIN ingestion.observation_withdrawal_key k ON k.observation_id = o.id AND k.carry_forward
            WHERE @scope = 'observation' AND b.source = @source
            ON CONFLICT DO NOTHING;
            SELECT ingestion.restrict_members(@source, @key, NULL) WHERE @scope = 'observation';
            """, new { source, scope, key, keys },
            transaction, cancellationToken: token));
        var change = ProjectionChange.Withdrawal(source, scope, key);
        await new FilingNoticeReview(connection, transaction, token).RecheckSourceAsync(source, "withdrawal");
        await new WithdrawalRechecks(connection, transaction, token).RefreshAsync(change);
        await PersonBirthDates.RemoveWithdrawnAsync(connection, transaction, source, token);
        await new FilingIdentity(connection, transaction, token).RefreshAsync(change, "withdrawal");
        await RecusalProjection.RefreshAsync(connection, transaction, source, token);
        await IdentityProjection.RecheckPositionHistoryAsync(connection, transaction, source, token);
        await BiographyReadingQueue.DiscardWithdrawnAsync(connection, transaction, source, token);
        await ProfessionalRevisionRepository.ReopenAsync(connection, transaction, source, token);
        await IdentityProjection.RecheckDocumentaryLinksAsync(connection, transaction, change, "withdrawal", token);
        await transaction.CommitAsync(token);
    }

    internal static Task<long> LockSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token) =>
        connection.QuerySingleAsync<long>(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES (@source) ON CONFLICT DO NOTHING;
            SELECT revision FROM ingestion.source WHERE key = @source FOR NO KEY UPDATE
            """, new { source }, transaction, cancellationToken: token));

    private static string? EditionError(ObservationSnapshot snapshot, IReadOnlyList<PreviousCoverage> previous,
        IReadOnlyDictionary<string, int> counts, long? correctedRevision, PrivateAdmission? privateAdmission = null,
        OrganizationFiling? filing = null, int? mappingChange = null)
    {
        if (filing is not null)
        {
            // Ordered by the publisher's correction number in HistoricalFilings.
            // A revocation is an explicit document with no public assertion.
            return filing.Document == snapshot.Document && (filing.Revoked
                ? snapshot.Observations.Count == 0
                : snapshot.Observations is [var observation] && observation == filing.Observation)
                ? null : "Le contenu ne correspond pas à la version du dépôt.";
        }

        if (snapshot.ReviewOnly && (snapshot.Received <= 0 || counts.Count != 0))
            return "Une revue interne exige des lignes reçues et aucune observation à publier.";
        if (counts.Count == 0 && !snapshot.ReviewOnly &&
            (snapshot.SupplementOf is null || snapshot.Received != 0 || snapshot.Rejected != 0))
            return "Une édition vide ne peut pas remplacer les observations courantes.";

        if (privateAdmission != PrivateAdmission.Review && previous.FirstOrDefault() is { } current)
        {
            var incoming = snapshot.Document;
            var publication = incoming.PublishedOn?.ToDateTime(TimeOnly.MinValue);
            if (current.PublishedOn is { } publishedOn && (publication is null || publication < publishedOn))
                return "La photographie est antérieure à la dernière version validée.";

            var supersedes = SourceCatalog.Find(snapshot.Source)?.Supersedes?.Invoke(incoming, current.Version, current.ProviderUpdatedAt);
            if (supersedes == false)
                return "Les références de cette édition contredisent la version validée.";

            var providerUpdate = incoming.ProviderUpdatedAt?.UtcDateTime;
            var providerAdvanced = providerUpdate is { } updated &&
                (current.ProviderUpdatedAt is null || updated > current.ProviderUpdatedAt);
            if (mappingChange < 0)
                return "La dernière édition a été collectée par une version plus récente du lecteur.";
            var remapsSameEdition = RemapsSameEdition(incoming, current) &&
                (current.ProviderUpdatedAt is null || providerUpdate >= current.ProviderUpdatedAt);
            var correctsEdition = current.Revision == correctedRevision && current.ExternalId == incoming.ExternalId;
            var laterReview = snapshot.ReviewOnly && incoming.CollectedAt.UtcDateTime > current.CollectedAt;
            var laterCollection = snapshot.TrackDocumentCorrections && incoming.ExternalId == current.ExternalId &&
                current.ProviderUpdatedAt is null && providerUpdate is null && incoming.CollectedAt.UtcDateTime > current.CollectedAt;
            if (current.PublishedOn == publication && !providerAdvanced && !remapsSameEdition && !correctsEdition &&
                !laterReview && !laterCollection && supersedes is not true)
                return "Deux photographies de la même édition ne peuvent pas être ordonnées.";
        }

        var previousCounts = previous.Where(row => row.Kind is not null).ToDictionary(row => row.Kind!, row => row.Observed);
        foreach (var (kind, minimum) in snapshot.MinimumCoverage)
        {
            // Count a proof moved to its own scope in this transaction only for the historical comparison.
            var observed = counts.GetValueOrDefault(kind);
            var retained = snapshot.RetainedCoverage?.GetValueOrDefault(kind) ?? 0;
            if (observed < minimum || observed + retained < previousCounts.GetValueOrDefault(kind) * 0.8)
                return $"La couverture de la photographie est anormalement réduite ({kind}).";
        }
        return null;
    }

    private static bool RemapsSameEdition(ObservationDocument incoming, PreviousCoverage current) =>
        current.ExternalId == incoming.ExternalId && current.Sha256 == incoming.Sha256 && current.Version != incoming.Version;

    private static string Kind(Observation observation) => observation switch
    {
        PersonObservation => "person",
        OrganizationObservation => "organization",
        PositionObservation => "position",
        RelationshipObservation => "relationship",
        InstitutionalAttachmentObservation => "institutional_attachment",
        EthicsOpinionObservation => "ethics_opinion",
        DeclarationObservation => "declaration",
        InterestObservation => "interest",
        LobbyingExerciseObservation => "lobbying_exercise",
        LobbyingActivityObservation => "lobbying_activity",
        LobbyingClientObservation => "lobbying_client",
        RegistryObservation registry => registry.Kind,
        AdministrativeDocumentObservation => "administrative_document",
        AdministrativeAssertionObservation => "administrative_assertion",
        WikidataClaimObservation => "wikidata_claim",
        NominalDecisionObservation => "nominal_decision",
        OfficialHolderAttestationObservation => "official_holder_attestation",
        RecusalObservation => "recusal",
        _ => throw new InvalidDataException("Type d’observation non pris en charge.")
    };

    // Make source-wide record withdrawals addressable by the same index as
    // other proof aliases, including acts and registered organizations.
    private static bool HasProjectionKey(Observation observation) =>
        (observation is PersonObservation { NamedAct: not null } or OrganizationObservation { RegistryIdentifiers.Length: > 0 }
            || observation.Registration is not null) &&
        observation.Evidence.SourceRecordId is { Length: > 0 } key && key != observation.Evidence.ExternalId;

    private static bool IsPublic(Observation observation) =>
        observation.Evidence.IsPublic && observation is not PositionObservation { TemporalStatus: "planned" } &&
        (observation is not PositionObservation { TemporalConflict: true } || observation.Evidence.AssertionKind == "declaration");

    private static string SerializeObservations(IReadOnlyList<Observation> observations, IReadOnlyDictionary<string, string> types) =>
        JsonSerializer.Serialize(observations.Select(observation =>
        {
            var evidence = observation.Evidence;
            var person = observation as PersonObservation;
            var named = person?.NamedAct;
            var registration = observation.Registration;
            if (named is not null && (string.IsNullOrWhiteSpace(named.Capacity) ||
                    named.Act.IssuedOn != evidence.ObservedOn || registration is not null) ||
                registration is not null && (registration.Act.IssuedOn != evidence.ObservedOn ||
                    !evidence.References.Contains(registration.Url)))
                throw new InvalidDataException("La référence de l’acte doit correspondre à sa pièce justificative.");
            var organization = observation as OrganizationObservation;
            var officialId = person?.OfficialId ?? organization?.OfficialId;
            var position = observation as PositionObservation;
            var classified = position?.PositionTypeLabel is null ? null : types.GetValueOrDefault(evidence.ExternalId);
            var link = observation as RelationshipObservation;
            var attachment = observation as InstitutionalAttachmentObservation;
            var declaration = observation as DeclarationObservation;
            var opinion = observation as EthicsOpinionObservation;
            var interest = observation as InterestObservation;
            var exercise = observation as LobbyingExerciseObservation;
            var lobbyingActivity = observation as LobbyingActivityObservation;
            var client = observation as LobbyingClientObservation;
            var decision = observation as NominalDecisionObservation;
            var attestation = observation as OfficialHolderAttestationObservation;
            var label = observation switch
            {
                PersonObservation holder => $"{holder.GivenName} {holder.FamilyName}",
                OfficialHolderAttestationObservation witness => witness.PersonName,
                OrganizationObservation entity => entity.DisplayName,
                PositionObservation office => office.Title,
                InstitutionalAttachmentObservation dated => dated.OfficeName,
                LobbyingActivityObservation activity => $"{activity.Subject} {string.Join(' ', activity.Domains)}",
                LobbyingClientObservation mention => $"{mention.Name} {mention.Identifier}",
                RelationshipObservation or DeclarationObservation or InterestObservation or LobbyingExerciseObservation
                    or RegistryObservation or DocumentaryReviewObservation or NominalDecisionObservation or RecusalObservation or EthicsOpinionObservation => "",
                _ => throw new InvalidDataException("Type d’observation non pris en charge.")
            };
            return new
            {
                external_id = evidence.ExternalId,
                source_record_id = evidence.SourceRecordId ?? evidence.ExternalId,
                kind = Kind(observation),
                locator = evidence.Locator,
                assertion_kind = evidence.AssertionKind,
                visibility = IsPublic(observation) ? "public" : "restricted",
                observed_on = evidence.ObservedOn,
                document_references = evidence.References,
                act_id = (named?.Act ?? registration?.Act)?.Key,
                act_capacity = named?.Capacity,
                cited_acts = named?.Citations.Select(act => act.Key).Distinct().ToArray(),
                registered_url = registration?.Url,
                needs_registration = named?.RequiresRegistration,
                proof_id = evidence.Capture?.Approval.DocumentId,
                recusal = observation is RecusalObservation item ? RecusalFields(item) : null,
                withdrawal_aliases = HasProjectionKey(observation)
                    ? (evidence.WithdrawalAliases ?? []).Append(evidence.SourceRecordId!).Distinct()
                    : evidence.WithdrawalAliases,
                document_aliases = evidence.DocumentAliases,
                carry_withdrawal = evidence.CarryWithdrawal,
                group_key = evidence.WithdrawalGroup,
                member_key = evidence.WithdrawalMember,
                member_aliases = evidence.MemberAliases,
                source_entity_id = person?.SourceEntityId ?? organization?.SourceEntityId,
                identifier_authority = officialId?.Authority ?? decision?.IdentifierAuthority ?? attestation?.IdentifierAuthority,
                registration_id = officialId?.Identifier,
                is_primary = officialId?.IsPrimary,
                mention_position_key = person?.MentionPositionKey,
                profile_authority = person?.OfficialId?.Dossier?.Authority,
                profile_locator = person?.OfficialId?.Dossier?.Locator,
                profile_url = person?.OfficialId?.Dossier?.Url,
                given_name = person?.GivenName,
                family_name = person?.FamilyName,
                normalized_name_parts = person is null || string.IsNullOrWhiteSpace(person.GivenName) ? null
                    : new[] { ObservationNames.Normalize(person.GivenName), ObservationNames.Normalize(person.FamilyName) },
                display_name = organization?.DisplayName,
                title = position?.Title ?? decision?.Title ?? attestation?.Title,
                title_is_placeholder = position?.TitleIsPlaceholder,
                normalized_label = attachment is null ? ObservationNames.Normalize(label) : ObservationNames.Institution(label),
                institution_key = organization is null ? null : ObservationNames.InstitutionalVariant(label),
                organization_kind = organization?.OrganizationKind,
                sector = organization?.Sector,
                original_type = organization?.OriginalType,
                former_names = organization?.FormerNames,
                registry_identifiers = organization?.RegistryIdentifiers,
                registry_authority = organization?.RegistryAuthority,
                siren_evidence = organization?.SirenEvidence?.ToString(),
                invalid_siret = organization?.InvalidSiret,
                published_acronym = organization?.Acronym,
                mission = organization?.Mission,
                website = organization?.Website,
                usage_name = organization?.UsageName,
                lobbying_sectors = organization?.LobbyingSectors,
                lobbying_categories = organization?.LobbyingCategories,
                lobbying_locators = organization?.LobbyingLocators,
                subject_key = link?.SubjectKey ?? attachment?.OfficeKey,
                object_key = link?.ObjectKey ?? attachment?.ParentKey,
                alternate_key = attachment?.AlternateKey,
                institution = attachment?.Institution is { } institution ? ObservationNames.Institution(institution) : null,
                updated_on = attachment?.UpdatedOn,
                relationship_type = link?.RelationshipType,
                person_key = position?.PersonKey ?? declaration?.PersonKey ?? interest?.PersonKey ?? decision?.PersonKey,
                decision_kind = decision?.DecisionKind,
                text_id = decision?.TextId ?? attestation?.TextId,
                article_id = decision?.ArticleId ?? attestation?.ArticleId,
                nor = decision?.Nor,
                excerpt = decision?.Excerpt ?? attestation?.Excerpt,
                signed_on = decision?.SignedOn ?? attestation?.SignedOn,
                context_locator = decision?.ContextLocator,
                context_excerpt = decision?.ContextExcerpt,
                extracted_role_title = decision?.ExtractedRoleTitle,
                government_role = decision?.GovernmentRole,
                government_capacity = decision?.Capacity?.ToString().ToLowerInvariant(),
                cabinet_issuer = decision?.CabinetIssuer,
                authority_role = attestation?.AuthorityRole,
                appointment_roles = attestation?.AppointmentRoles,
                signature_excerpt = attestation?.SignatureExcerpt,
                signature_locator = attestation?.SignatureLocator,
                structure_locator = attestation?.StructureLocator,
                citations = attestation is null ? (JsonElement?)null :
                    JsonSerializer.SerializeToElement(attestation.Citations, JsonSerializerOptions.Web),
                opinion_number = opinion?.Number,
                opinion_on = opinion?.OpinionOn,
                opinion_category = opinion?.Category,
                opinion_outcome = opinion?.Outcome,
                opinion_reference_url = opinion?.ReferenceUrl,
                opinion_subject = opinion?.NormalizedSubjectName,
                opinion_format = opinion?.PublicationFormat,
                issuer_name = interest?.IssuerName,
                capital_percentage = interest?.CapitalPercentage,
                share_count = interest?.ShareCount,
                valuation_euro = interest?.ValuationEuro,
                filing_authority = declaration?.FilingAuthority,
                provider_id = declaration?.ProviderId,
                provider_version = declaration?.ProviderVersion,
                declaration_kind = declaration?.DeclarationKind,
                filed_value = declaration?.FiledValue,
                filed_precision = declaration?.FiledPrecision,
                employer_person_key = position?.EmployerPersonKey,
                employer_position_key = position?.EmployerPositionKey,
                organization_key = position?.OrganizationKey ?? exercise?.OrganizationKey ?? lobbyingActivity?.OrganizationKey ?? client?.OrganizationKey,
                position_kind = position?.PositionTypeLabel is null ? position?.PositionKind : classified ?? "documented_position",
                position_type_label = classified is null ? null : position!.PositionTypeLabel!.Trim(),
                affiliation_role = position?.AffiliationReference == true ? "reference" : null,
                temporal_status = position?.TemporalStatus,
                effective_from = position?.EffectiveFrom ?? exercise?.StartsOn ?? decision?.EffectiveOn,
                effective_to = position?.EffectiveTo ?? exercise?.EndsOn,
                effective_from_precision = position?.EffectiveFromPrecision,
                effective_to_precision = position?.EffectiveToPrecision,
                source_published_on = position?.SourcePublishedOn ?? decision?.PublishedOn,
                temporal_conflict = position?.TemporalConflict,
                effective_from_raw = position?.EffectiveFromRaw,
                effective_to_raw = position?.EffectiveToRaw,
                declared_retained = position?.DeclaredRetained,
                municipality_code = position?.MunicipalityCode,
                municipality_code_locator = position?.MunicipalityCodeLocator,
                elected_at = position?.ElectedAt,
                source_status = position?.SourceStatus,
                mandate_basis = position?.Mandate?.Basis.ToString(),
                mandate_role = position?.Mandate?.Role,
                mandate_authorities = position?.Mandate?.Authorities,
                mandate_period = position?.MandatePeriod,
                function_start_locator = position?.FunctionStartLocator,
                function_end_locator = position?.FunctionEndLocator,
                lobbying_exercise_id = exercise?.ExerciseId ?? lobbyingActivity?.ExerciseId,
                lobbying_activity_id = lobbyingActivity?.ActivityId,
                lobbying_subject = lobbyingActivity?.Subject,
                lobbying_domains = lobbyingActivity?.Domains,
                lobbying_published_at = exercise?.PublishedAt ?? lobbyingActivity?.PublishedAt,
                lobbying_publication_value = exercise?.PublicationValue ?? lobbyingActivity?.PublicationValue,
                lobbying_expense_band_euro = exercise?.ExpenseBandEuro,
                lobbying_actions = lobbyingActivity?.Actions,
                lobbying_client_identifier_type = client?.IdentifierType,
                lobbying_client_identifier = client?.Identifier,
                lobbying_client_name = client?.Name,
                lobbying_former_client = client?.IsFormer,
                lobbying_client_added_at = client?.AddedAt,
                lobbying_client_deactivated_at = client?.DeactivatedAt,
                lobbying_client_ceased_on = client?.CeasedOn
            };
        }), CompactRows);

    private static readonly JsonSerializerOptions CompactRows = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record PreviousCoverage(Guid BatchId, long Revision, string ExternalId, string Version, string Sha256, DateTime? PublishedOn,
        DateTime? ProviderUpdatedAt, DateTime CollectedAt, bool Overlapping, string? Kind, int Observed);

    private const string CarryWithdrawalKeys = """
        INSERT INTO ingestion.withdrawal (source, scope, external_id)
        SELECT @Source, CASE WHEN item.carry_withdrawal = ANY(item.document_aliases)
            THEN 'document' ELSE 'observation' END, item.carry_withdrawal
        FROM ingestion.withdrawal AS w
        JOIN jsonb_to_recordset(CAST(@Rows AS jsonb)) AS item(external_id text, carry_withdrawal text, document_aliases text[])
          ON item.external_id = w.external_id
        WHERE w.source = @Source AND w.scope = 'observation' AND item.carry_withdrawal IS NOT NULL
        ON CONFLICT DO NOTHING
        """;

    private const string WriteWithdrawalKeys = """
        WITH bound AS (
            SELECT o.id, o.kind, input.*
            FROM json_to_recordset(CAST(@Rows AS json)) AS input(
                external_id text, document_aliases text[], withdrawal_aliases text[], carry_withdrawal text,
                group_key text, member_key text, member_aliases text[])
            JOIN ingestion.observation AS o USING (external_id)
            WHERE o.batch_id = @BatchId
        ), former_keys AS (
            INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id, carry_forward)
            SELECT bound.id, 'observation', alias.key,
                   alias.key IS NOT DISTINCT FROM carry_withdrawal OR (kind = 'position' AND alias.key = member_key) IS TRUE
            FROM bound
            CROSS JOIN LATERAL unnest(withdrawal_aliases || member_aliases || ARRAY[member_key]) AS alias(key)
            WHERE alias.key IS NOT NULL AND (member_key IS NULL OR alias.key <> bound.external_id)
            UNION ALL
            SELECT bound.id, 'document', alias.key, alias.key IS NOT DISTINCT FROM carry_withdrawal
            FROM bound
            CROSS JOIN LATERAL unnest(document_aliases) AS alias(key)
        )
        INSERT INTO ingestion.observation_exclusion_group (observation_id, group_key, member_key, member_aliases)
        SELECT bound.id, group_key, member_key, member_aliases
        FROM bound WHERE group_key IS NOT NULL
        """;

    private const string WriteObservationRows = """
        WITH supplied AS (
            SELECT *
            FROM jsonb_to_recordset(CAST(@Rows AS jsonb)) AS observation(
                external_id text, source_record_id text, kind text, locator text, assertion_kind text,
                visibility text, observed_on date, document_references text[], source_entity_id text,
                act_id text, act_capacity text, cited_acts text[], registered_url text, needs_registration boolean,
                document_aliases text[], carry_withdrawal text,
                decision_kind text, text_id text, article_id text, nor text, excerpt text, signed_on date,
                context_locator text, context_excerpt text, extracted_role_title text, government_role text,
                government_capacity text, cabinet_issuer jsonb,
                authority_role text, appointment_roles text[], signature_excerpt text,
                signature_locator text, structure_locator text, citations jsonb,
                opinion_number text, opinion_on date, opinion_category text, opinion_outcome text,
                opinion_reference_url text, opinion_subject text, opinion_format text,
                issuer_name text, capital_percentage numeric, share_count numeric, valuation_euro numeric,
                filing_authority text, provider_id text, provider_version text, declaration_kind text, filed_value text, filed_precision text,
                effective_from_raw text, effective_to_raw text, declared_retained boolean,
                municipality_code text, municipality_code_locator text,
                mandate_period jsonb, function_start_locator text, function_end_locator text,
                proof_id bigint, recusal jsonb, withdrawal_aliases text[], group_key text, member_key text, member_aliases text[],
                employer_person_key text, employer_position_key text,
                registration_id text, is_primary boolean, profile_authority text, profile_locator text, mention_position_key text,
                identifier_authority text, profile_url text, given_name text, family_name text, normalized_name_parts text[], display_name text, title text, normalized_label text,
                institution_key text, organization_kind text, sector text, original_type text, former_names text[],
                registry_identifiers text[], registry_authority boolean, siren_evidence text, invalid_siret boolean, person_key text, organization_key text,
                published_acronym text, mission text, website text, usage_name text,
                lobbying_sectors text[], lobbying_categories text[], lobbying_locators text[],
                subject_key text, object_key text, relationship_type text,
                alternate_key text, institution text, updated_on date,
                position_kind text, position_type_label text, title_is_placeholder boolean, affiliation_role text, temporal_status text, effective_from date, effective_to date,
                effective_from_precision text, effective_to_precision text, source_published_on date,
                temporal_conflict boolean, elected_at date, source_status text, mandate_basis text, mandate_role text, mandate_authorities text[],
                lobbying_exercise_id bigint, lobbying_activity_id text, lobbying_subject text, lobbying_domains text[],
                lobbying_published_at timestamp, lobbying_publication_value text, lobbying_expense_band_euro text,
                lobbying_actions jsonb, lobbying_client_identifier_type text, lobbying_client_identifier text,
                lobbying_client_name text, lobbying_former_client boolean, lobbying_client_added_at timestamp,
                lobbying_client_deactivated_at timestamp, lobbying_client_ceased_on date)
        ), withdrawn AS (
            SELECT external_id, kind, source_entity_id
            FROM supplied
            WHERE EXISTS (
                SELECT FROM ingestion.withdrawal AS w
                WHERE w.source = @Source AND w.scope = 'observation'
                  AND (w.external_id IN (supplied.external_id, supplied.source_record_id, supplied.member_key)
                       OR w.external_id = ANY(supplied.withdrawal_aliases)
                       OR w.external_id = ANY(supplied.member_aliases))
            ) OR EXISTS (
                SELECT FROM ingestion.withdrawal AS w
                WHERE w.source = @Source AND w.scope = 'document' AND w.external_id = ANY(supplied.document_aliases)
            ) OR EXISTS (
                SELECT FROM ingestion.withdrawal_group AS guard
                WHERE (guard.source, guard.group_key) = (@Source, supplied.group_key)
                  AND NOT supplied.member_key = ANY(guard.retained_keys)
            )
        ), retained AS (
            SELECT *
            FROM supplied
            WHERE NOT EXISTS (SELECT FROM withdrawn WHERE withdrawn.external_id = supplied.external_id)
              AND NOT EXISTS (
                  SELECT FROM withdrawn
                  WHERE (withdrawn.kind = 'person' AND withdrawn.source_entity_id = supplied.person_key)
                     OR (withdrawn.kind = 'organization' AND withdrawn.source_entity_id
                         IN (supplied.organization_key, supplied.subject_key, supplied.object_key))
              )
        ), observed AS (
            INSERT INTO ingestion.observation (
                batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility,
                observed_on, document_references)
            SELECT @BatchId, external_id, source_record_id, kind, locator, assertion_kind, visibility,
                   observed_on, document_references
            FROM retained
            RETURNING id, external_id
        ), named AS (
            INSERT INTO ingestion.named_act (observation_id, batch_id, act_id, role, cited_acts, needs_registration)
            SELECT observed.id, @BatchId, act_id, act_capacity, cited_acts, needs_registration
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'person' AND act_capacity IS NOT NULL
        ), registered AS (
            INSERT INTO ingestion.act_registration (observation_id, batch_id, act_id, url)
            SELECT observed.id, @BatchId, act_id, registered_url FROM observed JOIN retained USING (external_id)
            WHERE registered_url IS NOT NULL
        ), linked AS (
            INSERT INTO ingestion.observation_document (observation_id, document_id)
            SELECT observed.id, proof_id FROM observed JOIN retained USING (external_id)
            WHERE proof_id IS NOT NULL
        ), people AS (
            INSERT INTO ingestion.person_observation (
                observation_id, batch_id, source_entity_id, given_name, family_name, normalized_name, normalized_name_parts, identifier_authority, profile_url)
            SELECT observed.id, @BatchId, source_entity_id, given_name, family_name, normalized_label, normalized_name_parts, identifier_authority, profile_url
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'person'
        ), mentions AS (
            INSERT INTO ingestion.person_mention (observation_id, position_key)
            SELECT observed.id, mention_position_key
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'person' AND mention_position_key IS NOT NULL
        ), registrations AS (
            INSERT INTO ingestion.person_registration (observation_id, authority, identifier, is_primary, record_locator, profile_authority, profile_locator)
            SELECT observed.id, identifier_authority, registration_id, is_primary, locator, profile_authority, profile_locator
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'person' AND registration_id IS NOT NULL
        ), organizations AS (
            INSERT INTO ingestion.organization_observation (
                observation_id, batch_id, source_entity_id, display_name, normalized_name, institution_key, organization_kind,
                sector, original_type, former_names, registry_identifiers, registry_authority, siren_evidence, invalid_siret, published_acronym,
                mission, website, usage_name, lobbying_sectors, lobbying_categories, lobbying_locators)
            SELECT observed.id, @BatchId, source_entity_id, display_name, normalized_label, institution_key, organization_kind,
                   sector, original_type, former_names, registry_identifiers, coalesce(registry_authority, false), siren_evidence, invalid_siret, published_acronym,
                   mission, website, usage_name, lobbying_sectors, lobbying_categories, lobbying_locators
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'organization'
        ), organization_registrations AS (
            INSERT INTO ingestion.organization_registration (observation_id, authority, identifier, is_primary)
            SELECT observed.id, identifier_authority, registration_id, is_primary
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'organization' AND registration_id IS NOT NULL
        ), attachments AS (
            INSERT INTO ingestion.institutional_attachment (
                observation_id, office_key, alternate_key, office_name, parent_key, institution, updated_on)
            SELECT observed.id, subject_key, alternate_key, normalized_label, object_key, institution, updated_on
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'institutional_attachment'
        ), opinions AS (
            INSERT INTO ingestion.ethics_opinion_observation (
                observation_id, batch_id, opinion_number, opinion_on, category, outcome,
                reference_url, normalized_subject_name, publication_format)
            SELECT observed.id, @BatchId, opinion_number, opinion_on, opinion_category, opinion_outcome,
                   opinion_reference_url, opinion_subject, opinion_format
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'ethics_opinion'
        ), declarations AS (
            INSERT INTO ingestion.declaration_observation (
                observation_id, batch_id, person_key, provider_id, provider_version, declaration_kind, filed_value, filed_precision,
                filing_authority)
            SELECT observed.id, @BatchId, person_key, provider_id, provider_version, declaration_kind, filed_value, filed_precision,
                   filing_authority
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'declaration'
        ), decisions AS (
            INSERT INTO ingestion.nominal_decision_observation (
                observation_id, batch_id, person_key, decision_kind, text_id, article_id, title, nor, excerpt,
                signed_on, effective_on, published_on, context_locator, context_excerpt,
                extracted_role_title, government_role, government_capacity, cabinet_issuer, identifier_authority)
            SELECT observed.id, @BatchId, person_key, decision_kind, text_id, article_id, title, nor, excerpt,
                   signed_on, effective_from, source_published_on, context_locator, context_excerpt,
                   extracted_role_title, government_role, government_capacity, cabinet_issuer, identifier_authority
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'nominal_decision'
        ), attestations AS (
            INSERT INTO ingestion.official_holder_attestation (
                observation_id, batch_id, identifier_authority, text_id, article_id, normalized_name, authority_role, signed_on,
                article_excerpt, signature_excerpt, signature_locator, structure_locator, citations, title, appointment_roles)
            SELECT observed.id, @BatchId, identifier_authority, text_id, article_id, normalized_label, authority_role,
                   signed_on, excerpt, signature_excerpt, signature_locator, structure_locator, citations, title, appointment_roles
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'official_holder_attestation'
        ), interests AS (
            INSERT INTO ingestion.interest_observation (
                observation_id, batch_id, person_key, declaration_observation_id, interest_kind,
                issuer_name, capital_percentage, share_count, valuation_euro)
            SELECT observed.id, @BatchId, person_key, filing.id, 'direct_financial_participation',
                   issuer_name, capital_percentage, share_count, valuation_euro
            FROM observed JOIN retained USING (external_id)
            JOIN observed AS filing ON filing.external_id = retained.source_record_id
            WHERE kind = 'interest'
        ), relationships AS (
            INSERT INTO ingestion.relationship_observation (
                observation_id, batch_id, subject_key, object_key, relationship_type)
            SELECT observed.id, @BatchId, subject_key, object_key, relationship_type
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'relationship'
        ), positions AS (
            INSERT INTO ingestion.position_observation (
                observation_id, batch_id, person_key, organization_key, title, normalized_title, position_kind, position_type_label, title_is_placeholder,
                temporal_status, effective_from, effective_to, effective_from_precision, effective_to_precision, source_published_on,
                effective_from_raw, effective_to_raw, declared_retained, municipality_code, municipality_code_locator,
                temporal_conflict, elected_at, source_status, mandate_basis, mandate_role, mandate_authorities,
                affiliation_identity_role, employer_person_key, employer_position_key)
            SELECT observed.id, @BatchId, person_key, organization_key, title, normalized_label, position_kind, position_type_label, title_is_placeholder,
                   temporal_status, effective_from, effective_to, effective_from_precision, effective_to_precision, source_published_on,
                   effective_from_raw, effective_to_raw, declared_retained, municipality_code, municipality_code_locator,
                   temporal_conflict, elected_at, source_status, mandate_basis, mandate_role, mandate_authorities,
                   affiliation_role, employer_person_key, employer_position_key
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'position'
            RETURNING observation_id
        ), mandate_periods AS (
            INSERT INTO ingestion.mandate_period (
                observation_id, starts_on, ends_on, start_raw, end_raw, start_precision, end_precision,
                start_locator, end_locator, function_start_locator, function_end_locator)
            SELECT observed.id, period."StartsOn", period."EndsOn", period."StartRaw", period."EndRaw",
                   period."StartPrecision", period."EndPrecision", period."StartLocator", period."EndLocator",
                   function_start_locator, function_end_locator
            FROM observed JOIN retained USING (external_id)
            JOIN positions ON positions.observation_id = observed.id
            CROSS JOIN LATERAL jsonb_to_record(mandate_period) AS period(
                "StartsOn" date, "EndsOn" date, "StartRaw" text, "EndRaw" text,
                "StartPrecision" text, "EndPrecision" text, "StartLocator" text, "EndLocator" text)
            WHERE mandate_period IS NOT NULL
        )
        """;

    private const string CountObserved = "\nSELECT count(*)::integer FROM observed";

    private const string WriteLobbyingDetails = """
        , exercises AS (
            INSERT INTO ingestion.lobbying_exercise_observation (
                observation_id, batch_id, organization_key, exercise_id, starts_on, ends_on, published_at, publication_value,
                expense_band_euro)
            SELECT observed.id, @BatchId, organization_key, lobbying_exercise_id, effective_from, effective_to,
                   lobbying_published_at, lobbying_publication_value, lobbying_expense_band_euro
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'lobbying_exercise'
        ), activities AS (
            INSERT INTO ingestion.lobbying_activity_observation (
                observation_id, batch_id, organization_key, exercise_id, activity_id, subject, domains,
                published_at, publication_value, search_text)
            SELECT observed.id, @BatchId, organization_key, lobbying_exercise_id, lobbying_activity_id, lobbying_subject,
                   lobbying_domains, lobbying_published_at, lobbying_publication_value, normalized_label
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'lobbying_activity'
        ), actions AS (
            INSERT INTO ingestion.lobbying_action_detail (
                activity_observation_id, ordinal, locator, types, decision_types, public_official_categories, beneficiaries)
            SELECT observed.id, action.ordinal, detail."Locator", detail."Types", detail."DecisionTypes",
                   detail."PublicOfficialCategories", detail."Beneficiaries"
            FROM observed JOIN retained USING (external_id)
            CROSS JOIN LATERAL jsonb_array_elements(lobbying_actions) WITH ORDINALITY AS action(value, ordinal)
            CROSS JOIN LATERAL jsonb_to_record(action.value) AS detail(
                "Locator" text, "Types" text[], "DecisionTypes" text[],
                "PublicOfficialCategories" text[], "Beneficiaries" text[])
            WHERE kind = 'lobbying_activity'
        ), clients AS (
            INSERT INTO ingestion.lobbying_client_observation (
                observation_id, batch_id, organization_key, identifier_type, identifier, client_name, is_former,
                search_text, added_at, deactivated_at, ceased_on)
            SELECT observed.id, @BatchId, organization_key, lobbying_client_identifier_type, lobbying_client_identifier,
                   lobbying_client_name, lobbying_former_client, normalized_label, lobbying_client_added_at,
                   lobbying_client_deactivated_at, lobbying_client_ceased_on
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'lobbying_client'
        )
        """;
}
