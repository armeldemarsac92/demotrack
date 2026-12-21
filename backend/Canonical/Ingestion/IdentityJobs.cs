using Demotrack.Canonical.Knowledge;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical.Ingestion;

internal static class IdentityJobs
{
    internal static readonly EnrichmentJob Candidates = new("identity-candidates", null, AuditAsync,
        outcome => outcome is "idle" or "more", IdleInterval: TimeSpan.FromMinutes(1),
        ContinuationInterval: TimeSpan.FromSeconds(1));

    internal static void Register(IServiceCollection services, IConfiguration? config = null)
    {
        services.TryAddSingleton<IdentityOperations>();
        services.TryAddSingleton<IdentityEvidenceRechecks>();
        services.TryAddSingleton<IdentityCandidateAudit>();
        services.TryAddSingleton<IdentityExclusions>();
        RegisterLocal(services, new FilingIdentityReview());
        // Project accepted events and manual imports even on an offline worker.
        if (config?.GetValue<bool?>($"Sync:Sources:{Candidates.Kind}") != false)
            services.AddSingleton(Candidates);
        RegisterQueue(services, "appointment-proofs", (work, token) => work.AppointmentsAsync(token));
        RegisterQueue(services, "citation-proofs", (work, token) => work.CitationsAsync(token));
    }

    // Executed by the common job runner even when external synchronisation
    // is disabled. A fault or a quiet scope affects only its own cadence.
    internal static void RegisterLocal(IServiceCollection services, IdentityReviewFamily family)
    {
        services.AddSingleton(family);
        services.AddSingleton(LocalJob($"{family.Kind}/{family.Scope}",
            (provider, token) => provider.GetRequiredService<IdentityOperations>().ReviewNextAsync(family, token),
            TimeSpan.FromMinutes(1)));
    }

    private static void RegisterQueue(IServiceCollection services, string kind,
        Func<IdentityEvidenceRechecks, CancellationToken, Task<bool>> run) =>
        services.AddSingleton(LocalJob(kind,
            (provider, token) => run(provider.GetRequiredService<IdentityEvidenceRechecks>(), token),
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1)));

    private static EnrichmentJob LocalJob(string kind, Func<IServiceProvider, CancellationToken, Task<bool>> run,
        TimeSpan idle, TimeSpan? continuation = null) =>
        new(kind, null, async (provider, token) => await run(provider, token) ? "more" : "idle",
            outcome => outcome is "idle" or "more", IdleInterval: idle, ContinuationInterval: continuation);

    internal static async Task<string> AuditAsync(IServiceProvider services, CancellationToken token)
    {
        var page = await services.GetRequiredService<IdentityCandidateAudit>().AuditAsync(token, scheduled: true);
        if (page.Reviewed == 0)
            return "idle";
        services.GetRequiredService<ILogger<IdentityCandidateAudit>>().LogInformation(
            "Audit de {Reviewed} identités, {Candidates} avec pistes, {Overflow} dépassements, suite {HasMore}",
            page.Reviewed, page.Candidates, page.Overflow, page.HasMore);
        return page.HasMore ? "more" : "idle";
    }

    internal static async Task<string> ReconcileAsync(IServiceProvider services, CancellationToken token) =>
        await services.GetRequiredService<IdentityOperations>().ReconcileNextAsync(token) ? "more" : "idle";
}
