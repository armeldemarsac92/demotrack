using System.Globalization;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class ProfessionalPublicationWindows
{
    private static readonly TimeSpan Daily = TimeSpan.FromDays(1);
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(15);

    internal static async Task<(TimeSpan Delay, string? Outcome)> CollectAsync(IServiceProvider services, string source,
        Func<IServiceProvider, string?, CancellationToken, Task<SnapshotResult?>> import, DateTimeOffset now, CancellationToken token)
    {
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var db = await dataSource.OpenConnectionAsync(token);
        var repository = new ProfessionalPublicationWindowRepository(db, source);
        var recentDue = await repository.RecentDueAsync(now.UtcDateTime.Date, now, token);
        var result = await import(services, recentDue ? "auto" : "archive", token);
        if (result?.Outcome is "partial" or "rate-limited" or "collection-busy")
            return (Retry, result.Outcome);
        // A retry or a split window can have occupied the recent collection slot.
        return (recentDue ? Retry : Daily, result?.Outcome);
    }

    internal static bool ValidSelector(string selector)
    {
        try
        {
            Parse(selector, DateOnly.FromDateTime(TimeProvider.System.GetUtcNow().UtcDateTime));
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    internal static async Task<SnapshotResult?> ImportAsync(IServiceProvider services, string source, string? selector,
        Func<DateOnly, DateOnly, CancellationToken, Task<bool>> collect, CancellationToken token)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var window = Parse(selector, today);
        var automatic = selector is null or "auto" or "archive";
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var db = await dataSource.OpenConnectionAsync(token);
        var repository = new ProfessionalPublicationWindowRepository(db, source);
        if (!await repository.TryLockAsync(token))
            return new(null, 0, "collection-busy", 0);
        try
        {
            // Existing authorized captures can be resumed independently of the provider's cooldown.
            var stock = await ProfessionalPublication.ResumeAsync(services, source, token);
            if (automatic && stock?.Outcome is "accepted" or "unchanged")
                return stock;
            if (!await repository.ProviderReadyAsync(token))
                return new(null, 0, "rate-limited", 0);
            if (automatic)
            {
                var pending = await repository.PendingAsync(token);
                if (pending is null && selector == "archive")
                {
                    var cutoff = await repository.ArchiveCutoffAsync(token);
                    if (cutoff is null)
                        return new(null, 0, await repository.DeferredAsync(token) ? "partial" : "no-eligible-leads", 0);
                    pending = await repository.MissingAsync(DateOnly.FromDateTime(cutoff.Value).AddDays(1),
                        today.AddDays(-31), null, token);
                    if (pending is null)
                        return new(null, 0, await repository.DeferredAsync(token) ? "partial" : "archive-complete", 0);
                }
                else if (pending is null)
                {
                    pending = await repository.MissingAsync(window.From, window.Through, now.AddDays(-7), token);
                    if (pending is null)
                        return new(null, 0, await repository.DeferredAsync(token) ? "partial" : "catalogue-current", 0);
                }
                window = (pending.First, pending.Last);
            }
            await repository.BeginAsync(window.From, window.Through, token);
            bool complete;
            try
            {
                complete = await collect(window.From, window.Through, token);
            }
            catch (HttpRequestException error) when (!token.IsCancellationRequested && error.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                var blockedUntil = (error as PublicationRateLimitedException)?.BlockedUntil ?? DateTimeOffset.UtcNow.AddMinutes(15);
                await repository.RateLimitedAsync(window.From, window.Through, blockedUntil, token);
                return new(null, 0, "rate-limited", 0);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or InvalidDataException or TimeoutException or OperationCanceledException)
            {
                complete = false;
            }
            if (complete)
                await repository.CompleteAsync(window.From, window.Through, token);
            else if (window.From < window.Through)
                await repository.SplitAsync(window.From, window.Through, token);
            var resumed = await ProfessionalPublication.ResumeAsync(services, source, token) ?? stock;
            return !complete ? new SnapshotResult(resumed?.BatchId, resumed?.Revision ?? 0, "partial", resumed?.Observations ?? 0)
                : resumed ?? new SnapshotResult(null, 0, "catalogue-collected", 0);
        }
        finally
        {
            await repository.UnlockAsync();
        }
    }

    internal static (DateOnly From, DateOnly Through) Parse(string? selector, DateOnly today)
    {
        if (selector is null or "auto" or "archive")
            return (today.AddDays(-30), today);
        var parts = selector.Split("..", StringSplitOptions.None);
        if (parts.Length != 2 || !DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
            !DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var through) ||
            through < from || through.DayNumber - from.DayNumber > 30 || through > today)
            throw new ArgumentOutOfRangeException(nameof(selector), "Fenêtre de publication invalide (31 jours inclus au plus).");
        return (from, through);
    }
}
