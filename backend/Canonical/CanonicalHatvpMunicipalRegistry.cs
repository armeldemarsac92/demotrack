using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalHatvpMunicipalRegistry(
    NpgsqlDataSource dataSource, HatvpMunicipalRegistryConnector registry, TimeProvider clock,
    ILogger<CanonicalHatvpMunicipalRegistry> logger)
{
    public const string Source = HatvpMunicipalRegistryConnector.Source;
    private const int BatchSize = 12;
    private static readonly TimeSpan CommuneRetryDelay = TimeSpan.FromHours(6);

    public async Task<int> CollectAsync(CancellationToken token, CollectionLease? lease = null)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.hatvp_municipal_registry.check");
        var due = await DueAsync(clock.GetUtcNow(), token);
        if (due.Count == 0)
            return 0;

        var references = await registry.ReadReferencesAsync(token);
        var checkedCount = 0;
        var corroborated = 0;
        foreach (var group in due.GroupBy(mandate => mandate.MunicipalityCode))
        {
            var startedAt = clock.GetUtcNow();
            var observationDay = DateOnly.FromDateTime(startedAt.UtcDateTime);
            var code = group.Key;
            var archive = references.Archive.GetValueOrDefault(code);
            var geography = references.Geography.GetValueOrDefault(code);
            var archivedName = NameKey(archive?.Name);
            var matches = group.Where(mandate => archivedName.Length > 0 && geography is not null
                && NameKey(geography.Name) == archivedName && NameKey(WithoutDepartment(mandate.MunicipalityName, code)) == archivedName
                && mandate.StartsOn >= HatvpMunicipalRegistryConnector.ArchiveDate && mandate.StartsOn <= observationDay).ToHashSet();

            BiographyOrganizationAttestation? attestation = null;
            CurrentRegistration? registration = null;
            if (archive is not null && geography is not null && matches.Count > 0)
            {
                try
                {
                    var current = await registry.ReadCurrentAsync(code, token);
                    var currentName = current is null ? null : NameKey(current.Name);
                    registration = new CurrentRegistration(code, current?.Siren, currentName);
                    if (current is not null && current.Siren == archive.Siren && currentName == archivedName)
                        attestation = new BiographyOrganizationAttestation(archive.Siren, [archive.Evidence, geography.Evidence, current.Evidence]);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is
                    HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests } or InvalidDataException
                    or JsonException or IOException or TimeoutException or OperationCanceledException)
                {
                    // A transport or format problem does not change the last verified registration.
                    await DeferCommuneAsync(code, startedAt, clock.GetUtcNow() + CommuneRetryDelay, lease, token);
                    logger.LogWarning("Contrôle communal BANATIC reporté ({ErrorType}).", error.GetType().Name);
                    continue;
                }
            }

            var finishedAt = clock.GetUtcNow();
            var counts = await RecordGroupAsync(group, matches, attestation, registration, startedAt, finishedAt, lease, token);
            checkedCount += counts.Checked;
            corroborated += counts.Corroborated;
        }

        activity?.SetTag("mandate.corroborated", corroborated);
        logger.LogInformation("Mandats municipaux HATVP. {Checked} vérifiés, {Corroborated} corroborés.", checkedCount, corroborated);
        return checkedCount;
    }

    private async Task<List<Mandate>> DueAsync(DateTimeOffset now, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return (await connection.QueryAsync<Mandate>(new CommandDefinition("""
            SELECT mandate.position_observation_id AS PositionObservationId, mandate.municipality_code AS MunicipalityCode,
                   mandate.municipality_name AS MunicipalityName, mandate.starts_on AS StartsOn, mandate.revision
            FROM ingestion.current_hatvp_municipal_mandate AS mandate
            LEFT JOIN ingestion.hatvp_municipal_check AS check_row USING (position_observation_id)
            LEFT JOIN ingestion.hatvp_municipal_code_check AS code_check USING (municipality_code)
            WHERE (check_row.checked_at IS NULL OR check_row.checked_at <= @now - interval '30 days')
              AND (code_check.retry_after IS NULL OR code_check.retry_after <= @now)
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawal
                  WHERE (withdrawal.source, withdrawal.scope, withdrawal.external_id) =
                        (@Source, 'observation', mandate.position_key)
              )
            ORDER BY check_row.checked_at NULLS FIRST, mandate.municipality_code, mandate.position_observation_id
            LIMIT @BatchSize
            """, new { Source, BatchSize, now }, cancellationToken: token))).AsList();
    }

    private async Task DeferCommuneAsync(string code, DateTimeOffset startedAt, DateTimeOffset retryAfter,
        CollectionLease? lease, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourcesAsync(connection, transaction, lease, token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.hatvp_municipal_code_check AS code_check (municipality_code, retry_after)
            VALUES (@code, @retryAfter)
            ON CONFLICT (municipality_code) DO UPDATE SET retry_after = GREATEST(code_check.retry_after, EXCLUDED.retry_after)
            WHERE code_check.checked_at IS NULL OR code_check.checked_at <= @startedAt
            """, new { code, startedAt, retryAfter }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
    }

    private async Task<(int Checked, int Corroborated)> RecordGroupAsync(IEnumerable<Mandate> group, HashSet<Mandate> matches,
        BiographyOrganizationAttestation? attestation, CurrentRegistration? registration, DateTimeOffset startedAt,
        DateTimeOffset finishedAt, CollectionLease? lease, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockSourcesAsync(connection, transaction, lease, token);
        if (registration is not null && !await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT ingestion.record_hatvp_municipal_current(@Code, @Siren, @NameKey, @startedAt, @finishedAt)
            """, new { registration.Code, registration.Siren, registration.NameKey, startedAt, finishedAt },
            transaction, cancellationToken: token)))
        {
            return (0, 0);
        }

        var checkedCount = 0;
        var corroborated = 0;
        foreach (var mandate in group)
        {
            var confirmation = matches.Contains(mandate) ? attestation : null;
            // Recheck the position under the source lock after the provider request.
            var saved = await connection.QuerySingleOrDefaultAsync<SavedCheck>(new CommandDefinition("""
                INSERT INTO ingestion.hatvp_municipal_check AS check_row (position_observation_id, checked_at, siren, name_key)
                SELECT mandate.position_observation_id, @finishedAt, current.siren, current.name_key
                FROM ingestion.current_hatvp_municipal_mandate AS mandate
                LEFT JOIN ingestion.hatvp_municipal_code_check AS current ON current.municipality_code = mandate.municipality_code
                  AND (current.siren, current.name_key) = (@siren, @nameKey)
                  AND NOT ingestion.hatvp_municipal_siren_is_withdrawn(current.siren)
                WHERE mandate.position_observation_id = @PositionObservationId
                  AND NOT EXISTS (
                      SELECT FROM ingestion.withdrawal AS withdrawal
                      WHERE withdrawal.source = @Source AND withdrawal.scope = 'observation'
                        AND withdrawal.external_id = mandate.position_key
                  )
                ON CONFLICT (position_observation_id) DO UPDATE
                SET checked_at = EXCLUDED.checked_at, siren = EXCLUDED.siren, name_key = EXCLUDED.name_key
                WHERE check_row.checked_at <= @startedAt
                RETURNING siren
                """, new { Source, mandate.PositionObservationId, startedAt, finishedAt, siren = confirmation?.Siren,
                    nameKey = registration?.NameKey },
                transaction, cancellationToken: token));
            if (saved is null)
                continue;

            checkedCount++;
            await connection.ExecuteAsync(new CommandDefinition("""
                DELETE FROM ingestion.hatvp_municipal_reference WHERE position_observation_id = @PositionObservationId
                """, mandate, transaction, cancellationToken: token));
            if (confirmation is null || saved.Siren is null)
                continue;

            if (await StoreReferencesAsync(connection, transaction, mandate, confirmation.Sources, token) != confirmation.Sources.Length)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ingestion.hatvp_municipal_check SET siren = NULL, name_key = NULL
                    WHERE position_observation_id = @PositionObservationId
                    """, mandate, transaction, cancellationToken: token));
                continue;
            }
            var visible = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                WITH verified AS MATERIALIZED (
                    SELECT siren FROM ingestion.verified_hatvp_municipal_mandate WHERE position_observation_id = @PositionObservationId
                ), queued AS (
                    INSERT INTO knowledge.enrichment_request AS existing (kind, request_key, input_revision, priority)
                    SELECT 'entreprises', siren, @Revision, 30 FROM verified
                    ON CONFLICT (kind, request_key) DO UPDATE
                    SET (priority, next_attempt_at, attempts, admission_event_id, documentary_anchor_event_id,
                         documentary_proof_groups, documentary_context_event_ids, documentary_context_observation_ids) = (
                        SELECT GREATEST(existing.priority, EXCLUDED.priority),
                               CASE WHEN wake THEN statement_timestamp() ELSE existing.next_attempt_at END,
                               CASE WHEN wake THEN 0 ELSE existing.attempts END,
                               CASE WHEN wake THEN NULL ELSE existing.admission_event_id END,
                               CASE WHEN wake THEN NULL ELSE existing.documentary_anchor_event_id END,
                               CASE WHEN wake THEN NULL ELSE existing.documentary_proof_groups END,
                               CASE WHEN wake THEN NULL ELSE existing.documentary_context_event_ids END,
                               CASE WHEN wake THEN NULL ELSE existing.documentary_context_observation_ids END
                        FROM (VALUES (existing.lease_token IS NULL AND
                            (existing.outcome = 'unattested' OR existing.next_attempt_at IS NULL))) AS admission(wake)
                    )
                    WHERE existing.outcome IS DISTINCT FROM 'withdrawn'
                )
                SELECT EXISTS (SELECT FROM verified)
                """, mandate, transaction, cancellationToken: token));
            if (visible)
                corroborated++;
        }

        await transaction.CommitAsync(token);
        return (checkedCount, corroborated);
    }

    private static async Task LockSourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CollectionLease? lease, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT 1 FROM ingestion.source WHERE key = 'hatvp' FOR SHARE;
            SELECT 1 FROM ingestion.source WHERE key = @Source FOR UPDATE;
            """, new { Source }, transaction, cancellationToken: token));
        if (lease is not null)
            await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
    }

    private static Task<int> StoreReferencesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Mandate mandate,
        IReadOnlyList<BiographyOrganizationEvidence> references, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition("""
        WITH received AS MATERIALIZED (
            SELECT * FROM unnest(@keys, @versions, @producers, @titles, @urls, @licenses, @collectedDates,
                @publishedDates, @digests, @natures, @locators)
                AS row(document_key, version, producer, title, url, license, collected_at, published_on, sha256, nature, locator)
        ), supplied AS MATERIALIZED (
            SELECT * FROM received WHERE NOT EXISTS (
                SELECT FROM received WHERE ingestion.hatvp_municipal_document_is_withdrawn(document_key, version, url)
            )
        ), inserted AS (
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, published_on, sha256)
            SELECT @Source, document_key, version, producer, title, url, license, collected_at, published_on, sha256 FROM supplied
            ON CONFLICT (source, external_id, version, sha256) DO NOTHING RETURNING id, external_id
        )
        INSERT INTO ingestion.hatvp_municipal_reference (position_observation_id, document_id, nature, locator, observed_at)
        SELECT @PositionObservationId, coalesce(inserted.id, document.id), supplied.nature, supplied.locator, supplied.collected_at
        FROM supplied
        LEFT JOIN inserted ON inserted.external_id = supplied.document_key
        LEFT JOIN ingestion.document AS document ON (document.source, document.external_id, document.version, document.sha256) =
            (@Source, supplied.document_key, supplied.version, supplied.sha256)
        """, new
    {
        Source, mandate.PositionObservationId,
        keys = references.Select(reference => reference.Document.Id).ToArray(),
        versions = references.Select(reference => reference.Document.Id[..reference.Document.Id.LastIndexOf(':')] switch
        {
            "dgcl-communes" => $"dgcl-communes:{reference.Document.ExternalId}",
            "insee-communes" => $"insee-communes:{reference.Document.ExternalId}",
            var stableKey => stableKey
        }).ToArray(),
        producers = references.Select(reference => reference.Document.Producer).ToArray(),
        titles = references.Select(reference => reference.Document.Title).ToArray(),
        urls = references.Select(reference => reference.Document.Url).ToArray(),
        licenses = references.Select(reference => reference.Document.License).ToArray(),
        collectedDates = references.Select(reference => DateTimeOffset.Parse(reference.Document.CollectedAt,
            CultureInfo.InvariantCulture).ToUniversalTime()).ToArray(),
        publishedDates = references.Select(reference => DateOnly.TryParseExact(reference.Document.PublishedAt, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? (DateOnly?)date : null).ToArray(),
        digests = references.Select(reference => reference.Document.Sha256).ToArray(),
        natures = references.Select(reference => reference.Nature).ToArray(),
        locators = references.Select(reference => reference.Locator).ToArray()
    }, transaction, cancellationToken: token));

    private static string WithoutDepartment(string name, string code)
    {
        var department = code.StartsWith("97", StringComparison.Ordinal) || code.StartsWith("98", StringComparison.Ordinal)
            ? code[..3] : code[..2];
        var suffix = $" ({department})";
        return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
    }

    private static string NameKey(string? name) => string.Concat((name ?? string.Empty).Normalize(NormalizationForm.FormD)
        .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant));

    private sealed record Mandate(long PositionObservationId, string MunicipalityCode, string MunicipalityName, DateOnly StartsOn, long Revision);
    private sealed record CurrentRegistration(string Code, string? Siren, string? NameKey);
    private sealed record SavedCheck(string? Siren);
}
