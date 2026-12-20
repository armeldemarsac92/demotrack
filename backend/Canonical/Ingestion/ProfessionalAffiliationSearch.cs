using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class ProfessionalAffiliationSearch
{
    internal sealed record Lead(string RequestKey, string Siren, string EmployerName, string? UsageName,
        string? WebsiteOrigin, string GivenName, string FamilyName, DateTime AfterOn);

    internal static Task<string> RunAsync(IServiceProvider services, string source,
        Func<Lead, CancellationToken, Task<string>> search, CancellationToken token, bool requiresWebsite = false) =>
        RunAsync(services, source, (lead, _, cancellation) => search(lead, cancellation), token, requiresWebsite);

    internal static async Task<string> RunAsync(IServiceProvider services, string source,
        Func<Lead, Func<CancellationToken, Task<bool>>, CancellationToken, Task<string>> search,
        CancellationToken token, bool requiresWebsite = false)
    {
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var db = await dataSource.OpenConnectionAsync(token);
        var provider = new ProfessionalPublicationWindowRepository(db, source);
        if (!await provider.TryLockAsync(token))
            return "collection-busy";
        try
        {
            var resumed = await ProfessionalPublication.ResumeAsync(services, source, token);
            await ProfessionalAffiliationSearchRepository.RefreshAsync(db, source, requiresWebsite, token);
            if (resumed?.Outcome is "accepted" or "unchanged")
                return resumed.Outcome;
            if (!await provider.ProviderReadyAsync(token))
                return "rate-limited";
            if (await ProfessionalAffiliationSearchRepository.ClaimAsync(db, dataSource, source, requiresWebsite, token) is not { } repository)
                return resumed?.Outcome ?? "waiting";
            var current = await repository.CurrentAsync(token);
            if (current?.Lead is not { } lead || current.Documented)
                return await repository.FinishAsync(current?.Lead, "lead-unavailable", DateTimeOffset.UtcNow, null, token);

            async Task<bool> StillEligibleAsync(CancellationToken cancellation)
            {
                var live = await repository.CurrentAsync(cancellation);
                return live is { Documented: false } && lead == live.Lead && await provider.ProviderReadyAsync(cancellation);
            }

            string outcome;
            DateTimeOffset? blockedUntil = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(100));
            try
            {
                outcome = await StillEligibleAsync(timeout.Token) ? await search(lead, StillEligibleAsync, timeout.Token) : "lead-unavailable";
            }
            catch (HttpRequestException error) when (!token.IsCancellationRequested && error.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                blockedUntil = (error as PublicationRateLimitedException)?.BlockedUntil ?? DateTimeOffset.UtcNow.AddMinutes(15);
                outcome = "rate-limited";
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or InvalidDataException or TimeoutException or OperationCanceledException)
            {
                outcome = "incomplete-search";
            }
            outcome = await repository.FinishAsync(lead, outcome, DateTimeOffset.UtcNow, blockedUntil, token);
            if (outcome == "publication-pending" && await ProfessionalPublication.ResumeAsync(services, source, token) is { } result)
                return result.Outcome;
            return outcome;
        }
        finally
        {
            await provider.UnlockAsync();
        }
    }
}
