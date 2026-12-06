using Demotrack.Graph;

namespace Demotrack.Workers;

internal sealed class IdentityReconciler(GraphStore graph, TimeProvider clock, ILogger<IdentityReconciler> logger)
{
    public async Task<int> RunAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("identity.reconcile");
        var candidates = await graph.FindSenateIdentityEvidenceAsync(token);
        var accepted = 0;
        foreach (var evidence in candidates)
        {
            if (await graph.AcceptSenateIdentityAsync(evidence, clock.GetUtcNow().ToString("O"), token))
                accepted++;
        }
        activity?.SetTag("identity.candidates", candidates.Length);
        activity?.SetTag("identity.accepted", accepted);
        logger.LogInformation("Réconciliation d’identité, {Candidates} rapprochements corroborés, {Accepted} validations nouvelles",
            candidates.Length, accepted);
        return accepted;
    }

    public async Task<bool> RestoreAsync(string id, CancellationToken token)
    {
        var candidates = await graph.FindSenateIdentityEvidenceAsync(token);
        var evidence = candidates.SingleOrDefault(candidate => candidate.CanonicalId == id);
        return evidence is not null &&
            await graph.AcceptSenateIdentityAsync(evidence, clock.GetUtcNow().ToString("O"), token, restore: true);
    }
}
