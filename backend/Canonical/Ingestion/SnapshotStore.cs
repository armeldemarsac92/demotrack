using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Messaging;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record SnapshotResult(Guid? BatchId, long Revision, string Outcome, int Observations);

internal sealed class SnapshotStore(NpgsqlDataSource dataSource)
{
    public async Task<SnapshotResult> AcceptAsync(ObservationSnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var result = await AcceptAsync(connection, transaction, snapshot, "", null, cancellationToken);
        if (result.Outcome == "accepted")
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, string scope, long? correctedRevision, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.Source);
        using var activity = Telemetry.Activities.StartActivity("canonical.import");
        CommandDefinition Command(string sql, object parameters) =>
            new(sql, parameters, transaction, cancellationToken: cancellationToken);

        var revision = await LockSourceAsync(connection, transaction, snapshot.Source, cancellationToken);

        var nextRevision = revision + 1;
        var document = snapshot.Document;
        if (scope.Length != 0)
            document = document with { Version = FormattableString.Invariant($"{document.Version}:capture:{nextRevision}") };

        Task<bool> DocumentWithdrawnAsync() => connection.QuerySingleAsync<bool>(Command("""
            SELECT EXISTS (
                SELECT FROM ingestion.withdrawal
                WHERE source = @Source AND scope = 'document' AND external_id = @ExternalId
            )
            """, new { snapshot.Source, document.ExternalId }));

        if (await DocumentWithdrawnAsync())
            return new SnapshotResult(null, revision, "withdrawn", 0);

        var existing = await connection.QuerySingleOrDefaultAsync<SnapshotResult>(Command("""
            SELECT batch.id AS "BatchId", batch.revision AS "Revision", 'unchanged' AS "Outcome", 0 AS "Observations"
            FROM ingestion.document AS document
            JOIN ingestion.batch AS batch ON batch.document_id = document.id
            WHERE document.source = @Source AND document.external_id = @ExternalId
              AND document.version = @Version AND document.sha256 = @Sha256
              AND batch.contract_version = @ContractVersion AND batch.publication_scope = @scope
            """, new { snapshot.Source, document.ExternalId, document.Version, document.Sha256, ObservationSnapshot.ContractVersion, scope }));
        if (existing is not null)
            return existing;

        var previous = (await connection.QueryAsync<PreviousCoverage>(Command("""
            SELECT batch.revision AS "Revision", document.external_id AS "ExternalId",
                   document.version AS "Version", document.sha256 AS "Sha256",
                   document.published_on::timestamp AS "PublishedOn",
                   document.provider_updated_at AT TIME ZONE 'UTC' AS "ProviderUpdatedAt",
                   coverage.kind AS "Kind", coalesce(coverage.observed, 0) AS "Observed"
            FROM ingestion.batch AS batch
            JOIN ingestion.document AS document ON document.id = batch.document_id
            LEFT JOIN ingestion.batch_coverage AS coverage ON coverage.batch_id = batch.id
            WHERE batch.source = @Source AND batch.publication_scope = @scope
              AND batch.revision = CASE WHEN @scope = '' THEN @Revision ELSE (
                  SELECT revision FROM ingestion.source_scope WHERE (source, scope) = (@Source, @scope)
              ) END
            """, new { snapshot.Source, Revision = revision, scope }))).AsList();
        var counts = new Dictionary<string, int>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var observation in snapshot.Observations)
        {
            if (!keys.Add(observation.Evidence.ExternalId))
                throw new InvalidDataException("La même clé d’observation apparaît plusieurs fois dans l’édition.");
            var kind = Kind(observation);
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
        }
        if (EditionError(snapshot, previous, counts, correctedRevision) is { } error)
        {
            if (correctedRevision is null)
                throw new InvalidDataException(error);
            return new SnapshotResult(null, revision, "rejected", 0);
        }

        var documentId = await connection.QuerySingleAsync<long>(Command("""
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                                            published_on, sha256, provider_updated_at)
            VALUES (@Source, @ExternalId, @Version, @Producer, @Title, @Url, @License, @CollectedAt,
                    CAST(@PublishedOn AS date), @Sha256, @ProviderUpdatedAt)
            ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = EXCLUDED.sha256
            RETURNING id
            """, new
        {
            snapshot.Source,
            document.ExternalId,
            document.Version,
            document.Producer,
            document.Title,
            document.Url,
            document.License,
            CollectedAt = document.CollectedAt.ToUniversalTime(),
            PublishedOn = document.PublishedOn?.ToDateTime(TimeOnly.MinValue),
            document.Sha256,
            ProviderUpdatedAt = document.ProviderUpdatedAt?.ToUniversalTime()
        }));

        var batchId = Guid.NewGuid();
        await connection.ExecuteAsync(Command("""
            INSERT INTO ingestion.batch (id, source, revision, document_id, contract_version, received, rejected, publication_scope)
            VALUES (@BatchId, @Source, @Revision, @DocumentId, @ContractVersion, @Received, @Rejected, @scope);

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
            snapshot.Source,
            Revision = nextRevision,
            DocumentId = documentId,
            ObservationSnapshot.ContractVersion,
            snapshot.Received,
            snapshot.Rejected,
            Kinds = counts.Keys.ToArray(),
            Counts = counts.Values.ToArray()
        }));

        var count = await connection.QuerySingleAsync<int>(Command(WriteObservations,
            new { BatchId = batchId, snapshot.Source, Rows = SerializeObservations(snapshot.Observations) }));

        if ((scope.Length != 0 && count != snapshot.Observations.Count) || await DocumentWithdrawnAsync())
            return new SnapshotResult(null, revision, "withdrawn", 0);

        await connection.ExecuteAsync(Command("UPDATE ingestion.source SET revision = @Revision WHERE key = @Source",
            new { snapshot.Source, Revision = nextRevision }));
        await PostgreSqlOutbox.RecordAsync(connection, transaction,
            ObservationBatchAccepted.Create(batchId, snapshot.Source, nextRevision), cancellationToken);
        return new SnapshotResult(batchId, nextRevision, "accepted", count);
    }

    public async Task WithdrawAsync(string source, string scope, string key, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (scope is not ("document" or "observation"))
            throw new ArgumentOutOfRangeException(nameof(scope));

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourceAsync(connection, transaction, source, token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            VALUES (@source, @scope, @key) ON CONFLICT DO NOTHING;

            WITH affected AS (
                SELECT ARRAY(
                    SELECT id FROM knowledge.maintained_batch WHERE source = @source
                ) AS batches
            )
            SELECT knowledge.refresh_legal_units(batches, NULL, @scope, @key),
                   knowledge.reconcile_mandates(batches, @scope, @key)
            FROM affected;
            """, new { source, scope, key }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
    }

    internal static Task<long> LockSourceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string source, CancellationToken token) =>
        connection.QuerySingleAsync<long>(new CommandDefinition("""
            INSERT INTO ingestion.source (key) VALUES (@source) ON CONFLICT DO NOTHING;
            SELECT revision FROM ingestion.source WHERE key = @source FOR NO KEY UPDATE
            """, new { source }, transaction, cancellationToken: token));

    private static string? EditionError(ObservationSnapshot snapshot, IReadOnlyList<PreviousCoverage> previous,
        IReadOnlyDictionary<string, int> counts, long? correctedRevision)
    {
        if (counts.Count == 0)
            return "Une édition vide ne peut pas remplacer les observations courantes.";

        if (previous.FirstOrDefault() is { } current)
        {
            var incoming = snapshot.Document;
            var publication = incoming.PublishedOn?.ToDateTime(TimeOnly.MinValue);
            if (current.PublishedOn is { } publishedOn && (publication is null || publication < publishedOn))
                return "La photographie est antérieure à la dernière version validée.";

            var providerUpdate = incoming.ProviderUpdatedAt?.UtcDateTime;
            var providerAdvanced = providerUpdate is { } updated &&
                (current.ProviderUpdatedAt is null || updated > current.ProviderUpdatedAt);
            var remapsSameEdition = current.ExternalId == incoming.ExternalId && current.Sha256 == incoming.Sha256 &&
                current.Version != incoming.Version &&
                (current.ProviderUpdatedAt is null || providerUpdate >= current.ProviderUpdatedAt);
            var correctsEdition = current.Revision == correctedRevision && current.ExternalId == incoming.ExternalId;
            if (current.PublishedOn == publication && !providerAdvanced && !remapsSameEdition && !correctsEdition)
                return "Deux photographies de la même édition ne peuvent pas être ordonnées.";
        }

        var previousCounts = previous.Where(row => row.Kind is not null).ToDictionary(row => row.Kind!, row => row.Observed);
        foreach (var (kind, minimum) in snapshot.MinimumCoverage)
        {
            if (counts.GetValueOrDefault(kind) < Math.Max(minimum, previousCounts.GetValueOrDefault(kind) * 0.8))
                return $"La couverture de la photographie est anormalement réduite ({kind}).";
        }
        return null;
    }

    private static string Kind(Observation observation) => observation switch
    {
        PersonObservation => "person",
        OrganizationObservation => "organization",
        PositionObservation => "position",
        _ => throw new InvalidDataException("Type d’observation non pris en charge.")
    };

    private static string SerializeObservations(IReadOnlyList<Observation> observations) =>
        JsonSerializer.Serialize(observations.Select(observation =>
        {
            var evidence = observation.Evidence;
            var person = observation as PersonObservation;
            var organization = observation as OrganizationObservation;
            var position = observation as PositionObservation;
            var label = observation switch
            {
                PersonObservation holder => $"{holder.GivenName} {holder.FamilyName}",
                OrganizationObservation entity => entity.DisplayName,
                PositionObservation office => office.Title,
                _ => throw new InvalidDataException("Type d’observation non pris en charge.")
            };
            return new
            {
                external_id = evidence.ExternalId,
                source_record_id = evidence.SourceRecordId ?? evidence.ExternalId,
                kind = Kind(observation),
                locator = evidence.Locator,
                assertion_kind = evidence.AssertionKind,
                visibility = evidence.IsPublic && position?.TemporalStatus != "planned" ? "public" : "restricted",
                observed_on = evidence.ObservedOn,
                document_references = evidence.References,
                source_entity_id = person?.SourceEntityId ?? organization?.SourceEntityId,
                given_name = person?.GivenName,
                family_name = person?.FamilyName,
                normalized_name_parts = person is null || string.IsNullOrWhiteSpace(person.GivenName) ? null
                    : new[] { ObservationNames.Normalize(person.GivenName), ObservationNames.Normalize(person.FamilyName) },
                display_name = organization?.DisplayName,
                title = position?.Title,
                normalized_label = ObservationNames.Normalize(label),
                organization_kind = organization?.OrganizationKind,
                sector = organization?.Sector,
                original_type = organization?.OriginalType,
                former_names = organization?.FormerNames,
                registry_identifiers = organization?.RegistryIdentifiers,
                siren_evidence = organization?.SirenEvidence?.ToString(),
                invalid_siret = organization?.InvalidSiret,
                person_key = position?.PersonKey,
                organization_key = position?.OrganizationKey,
                position_kind = position?.PositionKind,
                temporal_status = position?.TemporalStatus,
                effective_from = position?.EffectiveFrom,
                effective_to = position?.EffectiveTo,
                mandate_basis = position?.Mandate?.Basis.ToString(),
                mandate_role = position?.Mandate?.Role,
                mandate_authorities = position?.Mandate?.Authorities
            };
        }));

    private sealed record PreviousCoverage(long Revision, string ExternalId, string Version, string Sha256, DateTime? PublishedOn,
        DateTime? ProviderUpdatedAt, string? Kind, int Observed);

    private const string WriteObservations = """
        WITH supplied AS (
            SELECT *
            FROM jsonb_to_recordset(CAST(@Rows AS jsonb)) AS observation(
                external_id text, source_record_id text, kind text, locator text, assertion_kind text,
                visibility text, observed_on date, document_references text[], source_entity_id text,
                given_name text, family_name text, normalized_name_parts text[], display_name text, title text, normalized_label text,
                organization_kind text, sector text, original_type text, former_names text[],
                registry_identifiers text[], siren_evidence text, invalid_siret boolean, person_key text, organization_key text,
                position_kind text, temporal_status text, effective_from date, effective_to date,
                mandate_basis text, mandate_role text, mandate_authorities text[])
        ), withdrawn AS (
            SELECT external_id, kind, source_entity_id
            FROM supplied
            WHERE EXISTS (
                SELECT FROM ingestion.withdrawal
                WHERE source = @Source AND scope = 'observation'
                  AND ingestion.withdrawal.external_id IN (supplied.external_id, supplied.source_record_id)
            )
        ), retained AS (
            SELECT *
            FROM supplied
            WHERE NOT EXISTS (SELECT FROM withdrawn WHERE withdrawn.external_id = supplied.external_id)
              AND NOT (
                  supplied.kind = 'position' AND EXISTS (
                      SELECT FROM withdrawn
                      WHERE (withdrawn.kind, withdrawn.source_entity_id)
                            IN (('person', supplied.person_key), ('organization', supplied.organization_key))
                  )
              )
        ), observed AS (
            INSERT INTO ingestion.observation (
                batch_id, external_id, source_record_id, kind, locator, assertion_kind, visibility,
                observed_on, document_references)
            SELECT @BatchId, external_id, source_record_id, kind, locator, assertion_kind, visibility,
                   observed_on, document_references
            FROM retained
            RETURNING id, external_id
        ), people AS (
            INSERT INTO ingestion.person_observation (
                observation_id, batch_id, source_entity_id, given_name, family_name, normalized_name, normalized_name_parts)
            SELECT observed.id, @BatchId, source_entity_id, given_name, family_name, normalized_label, normalized_name_parts
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'person'
        ), organizations AS (
            INSERT INTO ingestion.organization_observation (
                observation_id, batch_id, source_entity_id, display_name, normalized_name, organization_kind,
                sector, original_type, former_names, registry_identifiers, siren_evidence, invalid_siret)
            SELECT observed.id, @BatchId, source_entity_id, display_name, normalized_label, organization_kind,
                   sector, original_type, former_names, registry_identifiers, siren_evidence, invalid_siret
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'organization'
        ), positions AS (
            INSERT INTO ingestion.position_observation (
                observation_id, batch_id, person_key, organization_key, title, normalized_title, position_kind,
                temporal_status, effective_from, effective_to, mandate_basis, mandate_role, mandate_authorities)
            SELECT observed.id, @BatchId, person_key, organization_key, title, normalized_label, position_kind,
                   temporal_status, effective_from, effective_to, mandate_basis, mandate_role, mandate_authorities
            FROM observed JOIN retained USING (external_id)
            WHERE kind = 'position'
        )
        SELECT count(*)::integer FROM observed
        """;
}
