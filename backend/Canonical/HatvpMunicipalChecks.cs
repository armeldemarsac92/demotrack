using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HatvpMunicipalChecks(
    NpgsqlDataSource dataSource, HatvpMunicipalRegistryConnector registry, TimeProvider clock,
    ILogger<HatvpMunicipalChecks> logger)
{
    public const string Source = HatvpMunicipalRegistryConnector.Source;
    private const int BatchSize = 12;
    private static readonly string ArchiveVersion = FormattableString.Invariant($"dgcl-communes:{HatvpMunicipalRegistryConnector.ArchiveDate:yyyy-MM-dd}");
    private static readonly string GeographyVersion = FormattableString.Invariant($"insee-communes:{HatvpMunicipalRegistryConnector.GeographyDate:yyyy-MM-dd}");
    private static readonly TimeSpan CommuneRetryDelay = TimeSpan.FromHours(6);

    public async Task<int> CollectAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.hatvp_municipal_registry.check");
        var due = await DueAsync(clock.GetUtcNow(), token);
        if (due.Count == 0)
            return 0;

        var startedAt = clock.GetUtcNow();
        var references = await registry.ReadReferencesAsync(token);
        var checkedCount = 0;
        var corroborated = 0;
        foreach (var group in due.GroupBy(mandate => mandate.MunicipalityCode))
        {
            var observationDay = DateOnly.FromDateTime(startedAt.UtcDateTime);
            var code = group.Key;
            if (!references.Archive.TryGetValue(code, out var archive) || !references.Geography.TryGetValue(code, out var geography))
            {
                await DeferCommuneAsync(code, startedAt, clock.GetUtcNow() + CommuneRetryDelay, token);
                continue;
            }
            var archivedName = NameKey(archive.Name);
            var conflict = geography is null || archivedName.Length == 0 || NameKey(geography.Name) != archivedName;
            var matches = group.Where(mandate => NameKey(WithoutDepartment(mandate.MunicipalityName, code)) == archivedName
                && mandate.StartsOn >= HatvpMunicipalRegistryConnector.ArchiveDate && mandate.StartsOn <= observationDay)
                .Select(mandate => mandate.PositionObservationId).ToArray();

            BiographyOrganizationEvidence[] proofs = [];
            if (!conflict && matches.Length > 0)
            {
                try
                {
                    var current = await registry.ReadCurrentAsync(code, token);
                    if (current is not null && current.Siren == archive.Siren && NameKey(current.Name) == archivedName)
                        proofs = [archive.Evidence, geography!.Evidence, current.Evidence];
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is
                    HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests } or InvalidDataException
                    or JsonException or IOException or TimeoutException or OperationCanceledException)
                {
                    // A transport or format problem does not change the last verified registration.
                    await DeferCommuneAsync(code, startedAt, clock.GetUtcNow() + CommuneRetryDelay, token);
                    logger.LogWarning("Contrôle communal BANATIC reporté ({ErrorType}).", error.GetType().Name);
                    continue;
                }
            }

            var counts = await RecordAsync(code, group.Select(mandate => mandate.PositionObservationId).ToArray(),
                matches, conflict, archive, proofs, startedAt, token);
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
                   mandate.municipality_name AS MunicipalityName, mandate.starts_on AS StartsOn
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
              AND NOT EXISTS (
                  SELECT FROM ingestion.document AS proof
                  WHERE proof.source = @Source AND proof.version IN (@archive, @geography, 'banatic-commune:' || mandate.municipality_code)
                    AND ingestion.hatvp_municipal_document_is_withdrawn(proof.external_id, proof.version, proof.url)
              )
            -- A new HATVP edition creates new position IDs. Serve the least recently visited codes first.
            ORDER BY (
                SELECT max(previous.checked_at)
                FROM ingestion.position_observation AS role
                JOIN ingestion.hatvp_municipal_check AS previous ON previous.position_observation_id = role.observation_id
                WHERE role.municipality_code = mandate.municipality_code
            ) NULLS FIRST, check_row.checked_at NULLS FIRST, mandate.municipality_code, mandate.position_observation_id
            LIMIT @BatchSize
            """, new { Source, BatchSize, now, archive = ArchiveVersion, geography = GeographyVersion },
            cancellationToken: token))).AsList();
    }

    private async Task DeferCommuneAsync(string code, DateTimeOffset startedAt, DateTimeOffset retryAfter,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.hatvp_municipal_code_check AS code_check (municipality_code, retry_after)
            VALUES (@code, @retryAfter)
            ON CONFLICT (municipality_code) DO UPDATE SET retry_after = GREATEST(code_check.retry_after, EXCLUDED.retry_after)
            WHERE code_check.checked_at IS NULL OR code_check.checked_at <= @startedAt
            """, new { code, startedAt, retryAfter }, cancellationToken: token));
    }

    private async Task<(int Checked, int Corroborated)> RecordAsync(string code, long[] positions, long[] matches,
        bool conflict, HatvpMunicipalArchived archive, BiographyOrganizationEvidence[] proofs, DateTimeOffset startedAt,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object? values = null) =>
            new(sql, values, transaction, cancellationToken: token);

        // A late reply cannot restore a retired declaration or replace a newer check of the same commune.
        await connection.ExecuteAsync(Command("""
            SELECT key FROM ingestion.source WHERE key IN ('hatvp', @Source) ORDER BY key FOR NO KEY UPDATE;
            """, new { Source }));
        await connection.ExecuteAsync(Command(IdentityOperations.ResolutionLock));
        var requests = new LegalUnitRequestRepository(connection, transaction, token);
        var previous = await connection.QuerySingleOrDefaultAsync<string[]?>(Command("""
            SELECT array_agg(DISTINCT last.siren) FROM ingestion.hatvp_municipal_check AS last
            JOIN ingestion.position_observation AS role ON role.observation_id = last.position_observation_id
            WHERE role.municipality_code = @code AND last.siren IS NOT NULL
            """, new { code }));
        var finishedAt = clock.GetUtcNow();
        var siren = proofs.Length == 0 ? null : archive.Siren;
        var checkCode = conflict || matches.Length != 0 || previous?.Any(value => value != archive.Siren) == true;
        if (checkCode && !await connection.QuerySingleAsync<bool>(Command("""
            SELECT ingestion.record_hatvp_municipal_current(@code, @siren, @name, @startedAt, @finishedAt)
            """, new { code, siren, name = siren is null ? null : NameKey(archive.Name), startedAt, finishedAt })))
            return (0, 0);

        var saved = (await connection.QueryAsync<(long Id, string? Siren)>(Command("""
            INSERT INTO ingestion.hatvp_municipal_check AS check_row (position_observation_id, checked_at, siren, name_key)
            SELECT mandate.position_observation_id, @finishedAt, checked.siren, checked.name_key
            FROM ingestion.current_hatvp_municipal_mandate AS mandate
            LEFT JOIN ingestion.hatvp_municipal_code_check AS checked ON checked.municipality_code = mandate.municipality_code
              AND mandate.position_observation_id = ANY(@matches) AND checked.siren = @siren
            WHERE mandate.position_observation_id = ANY(@positions)
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawal AS withdrawal
                  WHERE (withdrawal.source, withdrawal.scope, withdrawal.external_id) = (@Source, 'observation', mandate.position_key)
              )
            ON CONFLICT (position_observation_id) DO UPDATE
            SET checked_at = EXCLUDED.checked_at, siren = EXCLUDED.siren, name_key = EXCLUDED.name_key
            WHERE check_row.checked_at <= @startedAt
            RETURNING position_observation_id, siren
            """, new { Source, finishedAt, matches, positions, startedAt, siren }))).AsList();
        var confirmed = saved.Where(row => row.Siren is not null).Select(row => row.Id).ToArray();
        await connection.ExecuteAsync(Command("""
            DELETE FROM ingestion.hatvp_municipal_reference WHERE position_observation_id = ANY(@ids)
            """, new { ids = saved.Select(row => row.Id).ToArray() }));
        if (confirmed.Length != 0)
        {
            if (await StoreReferencesAsync(connection, transaction, confirmed, proofs, token) != confirmed.Length * proofs.Length)
            {
                await connection.ExecuteAsync(Command("""
                    UPDATE ingestion.hatvp_municipal_check SET siren = NULL, name_key = NULL
                    WHERE position_observation_id = ANY(@confirmed)
                    """, new { confirmed }));
                confirmed = [];
            }
            else
                await requests.RequestAsync(target: siren);
        }
        if (previous is not null)
            await requests.InvalidateAsync(previous, []);
        var changed = (previous ?? []).Concat(siren is null ? [] : new[] { siren }).Distinct().ToArray();
        await new LegalUnitSupportRepository(connection, transaction, token).RefreshAsync(changed);
        await transaction.CommitAsync(token);
        return (saved.Count, confirmed.Length);
    }

    private static Task<int> StoreReferencesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long[] positions,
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
        SELECT id.position, coalesce(inserted.id, document.id), supplied.nature, supplied.locator, supplied.collected_at
        FROM supplied CROSS JOIN unnest(@positions) AS id(position)
        LEFT JOIN inserted ON inserted.external_id = supplied.document_key
        LEFT JOIN ingestion.document AS document ON (document.source, document.external_id, document.version, document.sha256) =
            (@Source, supplied.document_key, supplied.version, supplied.sha256)
        """, new
        {
            Source,
            positions,
            keys = references.Select(reference => reference.Document.Id).ToArray(),
            versions = references.Select(reference => reference.Nature switch
            {
                "municipal-archive" => ArchiveVersion,
                "municipal-geography" => GeographyVersion,
                _ => $"banatic-commune:{reference.Document.ExternalId}"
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

    private sealed record Mandate(long PositionObservationId, string MunicipalityCode, string MunicipalityName, DateOnly StartsOn);
}
