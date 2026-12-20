using Demotrack.Canonical.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class ParliamentaryHearingImport(NpgsqlDataSource dataSource, IConfiguration configuration,
    IEnumerable<HearingReader> readers, HearingCollectionWindows windows, DocumentExtraction extraction, TimeProvider clock,
    ILogger<ParliamentaryHearingImport>? logger = null)
{
    internal static void Register(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddTransient<HearingCollectionWindows>();
        services.TryAddTransient<ParliamentaryHearingImport>();
    }

    internal static string SearchEnabled(string kind) => $"Canonical:ParliamentaryAffiliationSearch:{kind}:Enabled";

    private HearingReader Reader(string source) => readers.SingleOrDefault(reader => reader.Adapter.Source == source)
        ?? throw new ArgumentOutOfRangeException(nameof(source));

    internal async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(string source, IConfiguration config,
        TimeSpan interval, CancellationToken token)
    {
        var partial = false;
        var changed = false;
        foreach (var selector in Reader(source).ScheduledSelectors(config))
        {
            var result = await ImportAsync(source, selector, token, scheduled: true);
            partial |= result?.Outcome == "partial";
            changed |= result?.Outcome == "accepted";
        }
        return (partial ? TimeSpan.FromMinutes(15) : interval, partial ? "partial" : changed ? "accepted" : "unchanged");
    }

    public async Task<SnapshotResult?> ImportAsync(string source, string selector, CancellationToken token, bool scheduled = false)
    {
        var reader = Reader(source);
        if (!reader.Adapter.IsSelector(selector))
            throw new InvalidDataException("Le sélecteur d’auditions parlementaires est invalide.");
        var origin = scheduled ? "scheduled_collection" : "manual_import";
        var collection = await reader.CollectAsync(selector, scheduled, token);
        var changed = false;
        var failedReports = 0;
        foreach (var report in collection.Reports)
        {
            try
            {
                if (await report.Read(token) is { } asset)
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
        var incomplete = collection.InvalidRows > 0 || failedReports > 0;
        if (incomplete)
            logger?.LogWarning("Collecte des auditions incomplète pour {Source} du {From} au {Through} ({InvalidRows} entrées invalides, {FailedReports} rapports indisponibles)",
                source, collection.Window?.From, collection.Window?.To, collection.InvalidRows, failedReports);
        if (collection.Window is { } covered)
            await windows.SaveAsync(source, collection.Archive, collection.Automatic, covered, !incomplete, token);
        return new(null, 0, incomplete ? "partial" : changed ? "accepted" : "unchanged", 0);
    }

    private static DateOnly CivilDate(DateTimeOffset value) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(value,
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")).DateTime);

    private void ReportFailure(string source, string operation, Exception error) =>
        logger?.LogWarning("Lecture des auditions interrompue pour {Source} pendant {Operation} ({ErrorType}, HTTP {StatusCode})",
            source, operation, error.GetType().Name, (int?)(error as HttpRequestException)?.StatusCode);

    private static bool IncompleteRead(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is InvalidDataException or HttpRequestException or OperationCanceledException or System.IO.IOException;
}
