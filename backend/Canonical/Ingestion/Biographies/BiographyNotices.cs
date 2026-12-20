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
        Func<CancellationToken, Task<SnapshotResult?>> import, CancellationToken token)
    {
        await using var db = await services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(token);
        var current = await BiographyCaptureRepository.ReadCaptureAsync(db, null, source, token);
        if (current is not null)
        {
            var delay = new DateTimeOffset(current.CapturedAt, TimeSpan.Zero) + interval - now;
            if (delay > TimeSpan.Zero)
                return (delay, null);
        }
        await db.CloseAsync();
        var result = await import(token);
        return (interval, result?.Outcome);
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
            (db, ids, token) => BiographyCapture.AllowedAsync(db, configuration, adapter.Source, ids, token),
            (extraction, token) => Enabled(configuration, adapter.Source)
                ? ResumeAsync(database, configuration, adapter, extraction, token, clients, clock)
                : Task.FromResult<SnapshotResult?>(null));

    private static bool Enabled(IConfiguration configuration, string source) =>
        configuration.GetValue("Canonical:Enrichment:Enabled", true) && configuration.GetValue($"Sync:Sources:{source}", true);

    internal static async Task<SnapshotResult?> ImportManifestAsync(IServiceProvider services, string? manifest, CancellationToken token)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        var collectedAt = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var connector = services.GetRequiredService<BiographyConnector>();
        var corrected = new HashSet<string>(StringComparer.Ordinal);
        var profiles = await connector.ReadAsync(manifest ?? Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath), token,
            (notice, company, ct) => BodaccAdministration.ReadAsync(services, notice, company, ct), id => corrected.Add(id));
        if (corrected.Count != 0)
        {
            var store = services.GetRequiredService<SnapshotStore>();
            foreach (var id in corrected)
                await store.WithdrawAsync("bodacc", "document", id, token);
        }
        var result = await BiographyManifest.AcceptAsync(database, profiles, collectedAt, token);
        if (result.Outcome is "accepted" or "unchanged")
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
