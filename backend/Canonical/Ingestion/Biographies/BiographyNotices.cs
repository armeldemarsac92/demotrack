using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical;

internal static class BiographyNotices
{
    internal const string CaptureVersion = "biographical-collection-v1";
    internal static ReadingAdapter Ecologie => BiographyAdapters.Ecologie;
    internal static ReadingAdapter Bercy => BiographyAdapters.Bercy;

    internal static void Register(IServiceCollection services)
    {
        services.TryAddSingleton<BiographyConnector>();
        services.TryAddSingleton<EcologieBiographyConnector>();
        services.TryAddSingleton<BercyBiographyConnector>();
    }

    internal static async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(IServiceProvider services,
        string source, TimeSpan interval, DateTimeOffset now,
        Func<CancellationToken, Task<SnapshotResult?>> import, CancellationToken token, TimeSpan? pendingInterval = null)
    {
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        var current = await BiographyCaptureRepository.ReadCaptureAsync(db, null, source, token);
        if (current is not null)
        {
            var next = !current.Completed && pendingInterval.HasValue ? pendingInterval.Value : interval;
            var delay = new DateTimeOffset(current.CapturedAt, TimeSpan.Zero) + next - now;
            if (delay > TimeSpan.Zero)
                return (delay, null);
        }
        await db.CloseAsync();
        var result = await import(token);
        return (result?.Outcome == "analysis-queued" ? pendingInterval ?? interval : interval, result?.Outcome);
    }

    internal static async Task<SnapshotResult?> ImportAsync(IServiceProvider services, ReadingAdapter adapter, CancellationToken token)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        var configuration = services.GetRequiredService<IConfiguration>();
        var collectedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var capture = await adapter.Capture(services, collectedAt, token);
        var staged = await BiographyCapture.StageAsync(database, configuration, adapter, capture.Notices, capture.Gone, capture.Received,
            capture.IndexHash, collectedAt, token);
        if (staged.Outcome == "analysis-queued" && configuration.GetValue("Canonical:Enrichment:Enabled", true) &&
            services.GetService<DocumentExtraction>() is { } extraction)
            return await ResumeAsync(database, configuration, adapter, extraction, token,
                services.GetRequiredService<IHttpClientFactory>(), services.GetRequiredService<TimeProvider>()) ?? staged;
        return staged;
    }

    internal static DocumentBatchSource BatchSource(NpgsqlDataSource database, IConfiguration configuration, ReadingAdapter adapter,
        IHttpClientFactory? clients = null, TimeProvider? clock = null) =>
        new(adapter.Source, () => Enabled(configuration, adapter.Source),
            (db, ids, token) => BiographyCapture.AllowedAsync(db, configuration, adapter.Source, ids, token, upload: true),
            (extraction, token) => Enabled(configuration, adapter.Source)
                ? ResumeAsync(database, configuration, adapter, extraction, token, clients, clock)
                : Task.FromResult<SnapshotResult?>(null))
        {
            AllowedHistory = (db, ids, token) => BatchDocument.AllowedAsync(db, adapter.Source, ids,
                doc => JsonSerializer.Deserialize<BiographyNoticeInput>(doc.Input) is { } input &&
                    input.Sha256 == doc.Sha256 && BiographyCapture.Permitted(configuration, adapter.Source, input, upload: true), token)
        };

    private static bool Enabled(IConfiguration configuration, string source) =>
        configuration.GetValue("Canonical:Enrichment:Enabled", true) && configuration.GetValue($"Sync:Sources:{source}", true);

    internal static async Task<SnapshotResult?> ImportManifestAsync(IServiceProvider services, string? manifest, CancellationToken token)
    {
        if (manifest is null && await ReadPendingManifestAsync(services, token) is { } pending)
            return await ResumeManifestAsync(services, pending, token);
        var notices = await BiographyConnector.LoadManifestAsync(manifest ??
            Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath), token);
        return await ImportManifestAsync(services, notices, token);
    }

    internal static async Task<SnapshotResult?> ResumeManifestAsync(IServiceProvider services, CancellationToken token) =>
        await ReadPendingManifestAsync(services, token) is { } pending
            ? await ResumeManifestAsync(services, pending, token)
            : null;

    private static async Task<PendingBiographyManifest?> ReadPendingManifestAsync(IServiceProvider services, CancellationToken token)
    {
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        return await BiographyCaptureRepository.ReadPendingManifestAsync(db, null, token);
    }

    private static async Task<SnapshotResult> ResumeManifestAsync(IServiceProvider services, PendingBiographyManifest pending, CancellationToken token)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (now < new DateTimeOffset(pending.CapturedAt, TimeSpan.Zero).AddHours(1))
            return new(null, pending.Revision, "analysis-queued", 0);
        return await ImportManifestAsync(services, pending.Notices.Select(n => n.Notice).ToArray(), token, pending);
    }

    private static async Task<SnapshotResult> ImportManifestAsync(IServiceProvider services, BiographyNotice[] notices,
        CancellationToken token, PendingBiographyManifest? recovery = null)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        var collectedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var connector = services.GetRequiredService<BiographyConnector>();
        var corrected = new HashSet<string>(StringComparer.Ordinal);
        var readings = new Dictionary<string, BodaccAdministration.Readings>(StringComparer.Ordinal);
        var profiles = await connector.ReadAsync(notices, token, (notice, record, company, ct) =>
        {
            if (!readings.TryGetValue(notice.Id, out var reading))
                readings.Add(notice.Id, reading = new BodaccAdministration.Readings(services));
            return reading.ReadAsync(record, company, ct);
        }, id => corrected.Add(id), recovery?.Notices.ToDictionary(n => n.Notice.Id, n => n.Sha256));
        if (corrected.Count != 0)
        {
            var store = services.GetRequiredService<SnapshotStore>();
            foreach (var id in corrected)
                await store.WithdrawAsync("bodacc", "document", id, token);
        }
        var pending = notices.Where(n => readings.TryGetValue(n.Id, out var reading) && reading.Pending)
            .ToDictionary(n => n.Id, StringComparer.Ordinal);
        var result = await BiographyManifest.AcceptAsync(database, profiles, collectedAt, token, pending, recovery?.CaptureId);
        if (recovery is null && result.Outcome is "accepted" or "unchanged" or "analysis-queued")
            await BiographySenateProfiles.CollectAsync(database, connector, collectedAt, token);
        return result;
    }

    internal static Task<SnapshotResult?> ResumeAsync(NpgsqlDataSource database, IConfiguration configuration, ReadingAdapter adapter,
        DocumentExtraction extraction, CancellationToken token, IHttpClientFactory? clients = null, TimeProvider? clock = null) =>
        new BiographyReading(database, configuration, adapter, extraction, clients, clock).ResumeAsync(token);

    internal sealed record ReadingAdapter(BiographyPublicationMapping Publication,
        Func<IServiceProvider, DateTimeOffset, CancellationToken, Task<BiographyNoticeCollection>> Capture,
        BiographyReadingContract Contract, string PassageLabel, Func<string, string[]> RoleAliases)
    {
        internal string Source => Publication.Source;
        internal Func<NpgsqlConnection, NpgsqlTransaction, BiographyCaptureNotice[], ILookup<string, (string Id, string Url, string Key)>,
            CancellationToken, Task<Dictionary<string, string[]>?>>? ReserveAliases
        { get; init; }
        internal Func<IEnumerable<BiographyFact>, IHttpClientFactory, TimeProvider, CancellationToken, Task<BiographyFact[]>>? Corroborate { get; init; }
    }
}
