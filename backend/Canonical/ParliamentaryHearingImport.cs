using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class ParliamentaryHearingImport(NpgsqlDataSource dataSource, IConfiguration configuration,
    AssembleeHearingConnector assembly, SenatHearingObservations senate, DocumentExtraction extraction, TimeProvider clock,
    ILogger<ParliamentaryHearingImport>? logger = null)
{
    public const string AssembleeSource = AssembleeHearingConnector.Source;
    public const string SenateSource = SenatHearingObservations.Source;
    public const string AssembleeSearch = "assemblee-affiliation-search";
    public const string SenateSearch = "senate-affiliation-search";
    private static readonly DateOnly LegislatureStart = new(2024, 7, 18);
    internal static string Authorizations(string source) => source switch
    {
        AssembleeSource => "Canonical:AssemblyReading:Authorizations",
        SenateSource => "Canonical:SenateReading:Authorizations",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    internal static void Register(IServiceCollection services)
    {
        if (services.Any(service => service.ServiceType == typeof(ParliamentaryHearingImport)))
            return;
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AssembleeHearingConnector>();
        services.TryAddSingleton<SenatHearingObservations>();
        services.TryAddTransient<ParliamentaryHearingImport>();
    }

    internal static string SearchEnabled(string kind) => $"Canonical:ParliamentaryAffiliationSearch:{kind}:Enabled";

    internal async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(string source, IConfiguration config,
        TimeSpan interval, CancellationToken token)
    {
        var recent = await ImportAsync(source, "auto", token, scheduled: true);
        var archive = source == AssembleeSource && config.GetValue($"Sync:Sources:{source}-archive", true)
            ? await ImportAsync(source, "archive", token, scheduled: true) : null;
        var partial = recent?.Outcome == "partial" || archive?.Outcome == "partial";
        return (partial ? TimeSpan.FromMinutes(15) : interval, partial ? "partial" :
            recent?.Outcome == "accepted" || archive?.Outcome == "accepted" ? "accepted" : "unchanged");
    }

    internal static bool IsSource(string source) => source is AssembleeSource or SenateSource;
    internal static bool IsEnrichment(string kind) => IsSource(kind) || kind is AssembleeSearch or SenateSearch;

    internal static bool IsSelector(string source, string selector)
    {
        if (selector == "auto")
            return IsSource(source);
        if (source == SenateSource)
            return SenatHearingObservations.IsSupportedSelector(selector) || SenatHearingObservations.ParseArchiveSelector(selector) is not null;
        if (source != AssembleeSource)
            return false;
        if (selector == "archive")
            return true;
        if (selector.StartsWith("publication:", StringComparison.Ordinal))
            return ParseWindow(selector["publication:".Length..]) is not null;
        if (selector.StartsWith("archive-retry:", StringComparison.Ordinal))
            return ParseWindow(selector["archive-retry:".Length..]) is { } retry && retry.To.DayNumber - retry.From.DayNumber < 7;
        var parts = selector.Split('/');
        return parts.Length is 1 or 2 && ReadDay(parts[0]) is { } value && value >= LegislatureStart &&
            (parts.Length == 1 || AssembleeHearingConnector.IsReportKey(parts[1]));
    }

    internal static (DateOnly From, DateOnly To)? ParseWindow(string selector)
    {
        var parts = selector.Split("..", StringSplitOptions.None);
        return parts is [var first, var last] && ReadDay(first) is { } from && ReadDay(last) is { } to &&
            from >= LegislatureStart && to.DayNumber - from.DayNumber is >= 0 and < 31 ? (from, to) : null;
    }

    private static DateOnly? ReadDay(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var day) ? day : null;

    private DateOnly Today => AssembleeHearingConnector.CivilDate(clock.GetUtcNow());

    public async Task<SnapshotResult?> ImportAsync(string source, string selector, CancellationToken token, bool scheduled = false)
    {
        if (!IsSelector(source, selector))
            throw new InvalidDataException("Le sélecteur d’auditions parlementaires est invalide.");
        var origin = scheduled ? "scheduled_collection" : "manual_import";
        var invalidRows = 0;
        var failedReports = 0;
        var changed = false;
        (DateOnly From, DateOnly To)? window = null;
        var archive = selector == "archive" || selector.StartsWith("archive-retry:", StringComparison.Ordinal);
        if (source == AssembleeSource)
        {
            IReadOnlyList<AssembleeHearingReport> reports;
            if (selector == "auto" || archive || selector.StartsWith("publication:", StringComparison.Ordinal))
            {
                window = selector == "auto" ? await RecentWindowAsync(token) :
                    selector == "archive" ? await ArchiveWindowAsync(scheduled, token) : ParseWindow(selector.Split(':', 2)[1]);
                if (window is null)
                    return new(null, 0, "unchanged", 0);
                if (window.Value.To > Today)
                    throw new InvalidDataException("La fenêtre de publication se termine dans le futur.");
                var catalogue = await assembly.ReadPublishedCatalogueAsync(window.Value.From, window.Value.To, token);
                reports = catalogue.Reports;
                invalidRows = catalogue.InvalidPublications.Count;
            }
            else
            {
                var parts = selector.Split('/');
                var day = ReadDay(parts[0])!.Value;
                if (day > Today)
                    throw new InvalidDataException("Le dépôt demandé est dans le futur.");
                if (parts.Length == 2)
                {
                    var report = await assembly.ReadDepositedReportAsync(day, parts[1], token);
                    reports = report is null ? [] : [report];
                    failedReports = report is null ? 1 : 0;
                }
                else
                    reports = await assembly.ReadCatalogueAsync(day, day, token);
            }
            foreach (var report in reports)
            {
                try
                {
                    var asset = await assembly.ReadAssetAsync(report, token);
                    changed |= await CaptureAsync(source, asset, origin, token);
                }
                catch (Exception error) when (IncompleteRead(error, token))
                {
                    ReportFailure(source, "collect", error);
                    failedReports++;
                }
            }
        }
        else if (SenatHearingObservations.IsSupportedSelector(selector))
        {
            var edition = await senate.ReadManualReportAsync(selector, token);
            if (edition.Asset is { } asset)
            {
                changed = await CaptureAsync(source, asset, origin, token);
            }
            else
                failedReports++;
        }
        else
        {
            var selection = SenatHearingObservations.ParseArchiveSelector(selector);
            var catalogue = selection is { } period ? await senate.ReadArchivedReportsAsync(period.From, period.Through, token) :
                await senate.ReadRecentReportsAsync(token);
            invalidRows = catalogue.InvalidRows.Count;
            if (selection is { } days)
                window = (days.From, days.Through);
            foreach (var report in catalogue.Reports)
            {
                try
                {
                    var edition = await senate.ReadCatalogueReportAsync(report, token);
                    if (edition.Asset is { } asset)
                        changed |= await CaptureAsync(source, asset, origin, token);
                    else
                        failedReports++;
                }
                catch (Exception error) when (IncompleteRead(error, token))
                {
                    ReportFailure(source, "collect", error);
                    failedReports++;
                }
            }
        }

        var incomplete = invalidRows > 0 || failedReports > 0;
        if (incomplete)
            logger?.LogWarning("Collecte des auditions incomplète pour {Source} du {From} au {Through} ({InvalidRows} entrées invalides, {FailedReports} rapports indisponibles)",
                source, window?.From, window?.To, invalidRows, failedReports);
        if (window is { } covered)
            await SaveWindowAsync(source, archive, selector == "auto", covered, !incomplete, token);
        return new(null, 0, incomplete ? "partial" : changed ? "accepted" : "unchanged", 0);
    }

    private async Task<(DateOnly From, DateOnly To)> RecentWindowAsync(CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var pending = await db.QuerySingleOrDefaultAsync<(DateTime From, DateTime To)?>(new CommandDefinition("""
            SELECT window_start::timestamp, window_end::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @AssembleeSource AND automatic AND NOT archive AND NOT complete AND NOT split
              AND (retry_after IS NULL OR retry_after <= statement_timestamp())
            ORDER BY window_start LIMIT 1
            """, new { AssembleeSource }, cancellationToken: token));
        if (pending is { } retry)
            return (DateOnly.FromDateTime(retry.From), DateOnly.FromDateTime(retry.To));
        var last = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
            SELECT max(window_end)::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @AssembleeSource AND automatic AND NOT archive
            """, new { AssembleeSource }, cancellationToken: token));
        var today = Today;
        var start = Max(LegislatureStart, today.AddDays(-6));
        if (last is { } covered && DateOnly.FromDateTime(covered) < start)
            start = Max(LegislatureStart, DateOnly.FromDateTime(covered).AddDays(1));
        var through = start.AddDays(6);
        return (start, through < today ? through : today);
    }

    private async Task<(DateOnly From, DateOnly To)?> ArchiveWindowAsync(bool scheduled, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        var earliest = LegislatureStart;
        if (scheduled)
        {
            var requested = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition("""
                SELECT min(after_on)::timestamp FROM knowledge.pending_parliamentary_affiliation
                """, cancellationToken: token));
            if (requested is null)
                return null;
            earliest = Max(earliest, DateOnly.FromDateTime(requested.Value).AddDays(1));
        }
        var pending = await db.QuerySingleOrDefaultAsync<(DateTime From, DateTime To)?>(new CommandDefinition("""
            SELECT window_start::timestamp, window_end::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @AssembleeSource AND archive AND NOT complete AND NOT split
              AND window_end >= @earliest AND (retry_after IS NULL OR retry_after <= statement_timestamp())
            ORDER BY window_start LIMIT 1
            """, new { AssembleeSource, earliest = earliest.ToDateTime(TimeOnly.MinValue) }, cancellationToken: token));
        if (pending is { } retry)
            return (DateOnly.FromDateTime(retry.From), DateOnly.FromDateTime(retry.To));
        // A manually retried old window cannot skip the uncollected interval above it.
        var windows = await db.QueryAsync<(DateTime From, DateTime To)>(new CommandDefinition("""
            SELECT window_start::timestamp, window_end::timestamp FROM ingestion.hearing_collection_window
            WHERE source = @AssembleeSource AND archive AND window_end >= @earliest
            ORDER BY window_end DESC, window_start
            """, new { AssembleeSource, earliest = earliest.ToDateTime(TimeOnly.MinValue) }, cancellationToken: token));
        var to = Today.AddDays(-7);
        foreach (var covered in windows)
        {
            if (DateOnly.FromDateTime(covered.To) < to)
                break;
            if (DateOnly.FromDateTime(covered.From) <= to)
                to = DateOnly.FromDateTime(covered.From).AddDays(-1);
        }
        return to < earliest ? null : (Max(earliest, to.AddDays(-6)), to);
    }

    private async Task SaveWindowAsync(string source, bool archive, bool automatic, (DateOnly From, DateOnly To) window, bool complete,
        CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var split = (archive || automatic) && !complete && window.From < window.To;
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.hearing_collection_window (source, archive, window_start, window_end, complete, split, retry_after, automatic)
            VALUES (@source, @archive, @from, @to, @complete, @split,
                CASE WHEN (@archive OR @automatic) AND NOT @complete AND NOT @split THEN statement_timestamp() + interval '1 day' END, @automatic)
            ON CONFLICT (source, archive, window_start, window_end) DO UPDATE
            SET complete = EXCLUDED.complete, split = EXCLUDED.split, retry_after = EXCLUDED.retry_after,
                automatic = EXCLUDED.automatic OR ingestion.hearing_collection_window.automatic, checked_at = statement_timestamp()
            """, new { source, archive, automatic, from = window.From.ToDateTime(TimeOnly.MinValue), to = window.To.ToDateTime(TimeOnly.MinValue), complete, split }, tx, cancellationToken: token));
        if (split)
        {
            var middle = window.From.AddDays((window.To.DayNumber - window.From.DayNumber) / 2);
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.hearing_collection_window (source, archive, automatic, window_start, window_end, complete)
                VALUES (@source, @archive, @automatic, @from, @middle, false), (@source, @archive, @automatic, @next, @to, false)
                ON CONFLICT DO NOTHING
                """, new { source, archive, automatic, from = window.From.ToDateTime(TimeOnly.MinValue), middle = middle.ToDateTime(TimeOnly.MinValue), next = middle.AddDays(1).ToDateTime(TimeOnly.MinValue), to = window.To.ToDateTime(TimeOnly.MinValue) }, tx, cancellationToken: token));
        }
        await tx.CommitAsync(token);
    }

    private static DateOnly Max(DateOnly left, DateOnly right) => left > right ? left : right;
    private void ReportFailure(string source, string operation, Exception error) =>
        logger?.LogWarning("Lecture des auditions interrompue pour {Source} pendant {Operation} ({ErrorType}, HTTP {StatusCode})",
            source, operation, error.GetType().Name, (int?)(error as HttpRequestException)?.StatusCode);

    private static bool IncompleteRead(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is InvalidDataException or HttpRequestException or OperationCanceledException or System.IO.IOException;
}
