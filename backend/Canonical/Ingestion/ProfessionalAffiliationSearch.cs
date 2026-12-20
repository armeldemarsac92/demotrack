using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class ProfessionalAffiliationSearch
{
    private const int CandidatesPerPass = 3;
    private static readonly TimeSpan SearchInterval = TimeSpan.FromDays(30);
    private static readonly TimeSpan FailureInterval = TimeSpan.FromDays(7);

    internal sealed record Lead(string RequestKey, string Siren, string EmployerName, string? UsageName,
        string? WebsiteOrigin, string GivenName, string FamilyName, DateTime AfterOn);
    internal sealed record Candidate(string Reference, string CatalogueVersion,
        Func<CancellationToken, Task<ProfessionalPublication.Piece>> Read);

    internal static Task<string> RunAsync(IServiceProvider services, string source,
        Func<Lead, CancellationToken, Task<string>> search, CancellationToken token, bool requiresWebsite = false) =>
        RunAsync(services, source, (lead, _, cancellation) => search(lead, cancellation), token, requiresWebsite);

    internal static Task<string> RunAsync(IServiceProvider services, string source,
        Func<Lead, Func<CancellationToken, Task<bool>>, CancellationToken, Task<string>> search,
        CancellationToken token, bool requiresWebsite = false) =>
        RunCoreAsync(services, source, (lead, _, eligible, cancellation) => search(lead, eligible, cancellation),
            token, requiresWebsite);

    internal static Task<string> RunCatalogueAsync(IServiceProvider services, string source,
        Func<Lead, CancellationToken, Task<Candidate[]?>> catalogue, CancellationToken token) =>
        RunCoreAsync(services, source, async (lead, repository, eligible, cancellation) =>
        {
            var candidates = await catalogue(lead, cancellation);
            if (!await eligible(cancellation))
                return "lead-unavailable";
            if (candidates is null)
                return "search-window-pending";
            return await TraverseAsync(services, source, repository, lead, candidates, eligible, cancellation);
        }, token);

    private static async Task<string> TraverseAsync(IServiceProvider services, string source,
        ProfessionalAffiliationSearchRepository repository, Lead lead, Candidate[] candidates,
        Func<CancellationToken, Task<bool>> eligible, CancellationToken token)
    {
        if (candidates.Length == 0)
            return "no-documentary-claim";
        var progress = await repository.ProgressAsync(token);
        ProfessionalAffiliationSearchRepository.Examined? Previous(Candidate candidate) =>
            progress.TryGetValue(candidate.Reference, out var examined) && examined.CatalogueVersion == candidate.CatalogueVersion
                ? examined : null;

        var now = DateTime.UtcNow;
        // Discover new references and changed cards before retrying failed or aged
        // references. An article body can change even if the catalogue card does not.
        var pending = candidates.Select(candidate => (Candidate: candidate, Previous: Previous(candidate)))
            .Where(item => item.Previous is null || item.Previous.CheckedAt <= now -
                (item.Previous.Outcome == "incomplete-search" ? FailureInterval : SearchInterval))
            .OrderBy(item => item.Previous is null ? 0 : 1)
            .ThenBy(item => item.Previous?.CheckedAt)
            .ToArray();

        foreach (var item in pending.Take(CandidatesPerPass))
        {
            if (!await eligible(token))
                return "lead-unavailable";
            var candidate = item.Candidate;
            SourceDocument? document = null;
            string outcome;
            try
            {
                var piece = await candidate.Read(token);
                if (!await eligible(token))
                    return "lead-unavailable";
                outcome = await ProfessionalPublication.CaptureAsync(services, source, piece, token);
                document = piece.Document;
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException { StatusCode: not System.Net.HttpStatusCode.TooManyRequests } or
                    InvalidDataException or TimeoutException or OperationCanceledException)
            {
                // Retry a failed article independently of the rest of the catalogue.
                outcome = "incomplete-search";
            }
            if (!await repository.RecordAsync(lead, candidate, document, outcome, token))
                return "lead-unavailable";
            progress[candidate.Reference] = new(candidate.Reference, candidate.CatalogueVersion, outcome, now);
        }
        if (pending.Length > CandidatesPerPass)
            return "search-partial";
        if (candidates.Any(candidate => Previous(candidate)?.Outcome == "incomplete-search"))
            return "incomplete-search";
        return candidates.Any(candidate => Previous(candidate)?.Outcome == "captured") ? "publication-pending" : "transfer-pending";
    }

    private static async Task<string> RunCoreAsync(IServiceProvider services, string source,
        Func<Lead, ProfessionalAffiliationSearchRepository, Func<CancellationToken, Task<bool>>, CancellationToken, Task<string>> search,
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
                outcome = await StillEligibleAsync(timeout.Token) ? await search(lead, repository, StillEligibleAsync, timeout.Token) : "lead-unavailable";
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
