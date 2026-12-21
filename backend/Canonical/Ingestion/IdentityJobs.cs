using Demotrack.Canonical.Knowledge;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Demotrack.Canonical.Ingestion;

internal static class IdentityJobs
{
    internal static void Register(IServiceCollection services)
    {
        services.TryAddSingleton<IdentityOperations>();
        services.TryAddSingleton<IdentityCandidateAudit>();
        services.TryAddSingleton<IdentityExclusions>();
    }

    // Publication recovery is local. It never schedules a download or a model call.
    internal static readonly EnrichmentJob PublishedProofs = new("published-proofs", null,
        async (services, token) =>
            await services.GetRequiredService<IdentityOperations>().RecheckPublishedProofsAsync(token) ? "more" : "idle",
        outcome => outcome is "idle" or "more", IdleInterval: TimeSpan.FromMinutes(1));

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
