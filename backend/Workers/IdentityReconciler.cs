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
        var dilaJorfCandidates = 0;
        if (await graph.ReadDilaJorfReviewBatchAsync(token) is { } batch)
        {
            var review = await graph.ReviewDilaJorfIdentitiesAsync(token, jorfDocumentIds: batch.JorfDocumentIds);
            dilaJorfCandidates = review.Corroborated.Length;
            await graph.InvalidateDilaJorfIdentitiesAsync(batch, review, clock.GetUtcNow().ToString("O"), token);
            foreach (var evidence in review.Corroborated.Where(evidence => evidence.DilaDocumentId == batch.DilaDocumentId))
            {
                if (await graph.AcceptDilaJorfIdentityAsync(evidence, batch, clock.GetUtcNow().ToString("O"), token))
                    accepted++;
            }
            await graph.CompleteDilaJorfReviewAsync(batch, token);
            Telemetry.IdentityReviews.Add(review.AffectedPeople.Length - dilaJorfCandidates,
                new KeyValuePair<string, object?>("status", "unconfirmed"),
                new KeyValuePair<string, object?>("rule", "dila-jorf"));
        }
        var (hatvpCandidates, acceptedHatvp) = await ReconcileHatvpAsync(token);
        var (governmentCandidates, acceptedGovernment) =
            await graph.ReconcileHatvpGovernmentIdentitiesAsync(clock.GetUtcNow().ToString("O"), token);
        accepted += acceptedHatvp + acceptedGovernment;
        var candidateCount = candidates.Length + dilaJorfCandidates + hatvpCandidates + governmentCandidates;
        activity?.SetTag("identity.candidates", candidateCount);
        activity?.SetTag("identity.accepted", accepted);
        Telemetry.IdentityReviews.Add(accepted, new KeyValuePair<string, object?>("status", "confirmed"));
        logger.LogInformation("Réconciliation d’identité, {Candidates} rapprochements corroborés, {Accepted} validations nouvelles",
            candidateCount, accepted);
        return accepted;
    }

    public async Task<(int Candidates, int Accepted)> ReconcileHatvpAsync(CancellationToken token, string? restoreId = null)
    {
        if (restoreId is null)
            await graph.InvalidateObsoleteHatvpParliamentLinksAsync(clock.GetUtcNow().ToString("O"), token);

        var candidates = (await graph.FindHatvpParliamentEvidenceAsync(token))
            .GroupBy(candidate => (candidate.ActorId, candidate.DeclarantId))
            .Select(group => group.MinBy(candidate => candidate.ReferenceId, StringComparer.Ordinal)!)
            .ToArray();
        var accepted = 0;
        foreach (var candidate in candidates)
        {
            if ((restoreId is null || restoreId == "canonical:person:" + candidate.ActorId) &&
                await graph.AcceptHatvpParliamentIdentityAsync(candidate, clock.GetUtcNow().ToString("O"), token, restoreId is not null))
                accepted++;
        }

        return (candidates.Length, accepted);
    }

    public async Task<bool> RestoreAsync(string id, CancellationToken token)
    {
        const string canonicalPrefix = "canonical:person:";
        if (id.StartsWith(canonicalPrefix + "dila:person:", StringComparison.Ordinal))
        {
            var restoredAppointment = false;
            var batch = await graph.ReadDilaJorfReviewBatchAsync(token, pendingOnly: false);
            if (batch is not null)
            {
                var review = await graph.ReviewDilaJorfIdentitiesAsync(token, id[canonicalPrefix.Length..]);
                var appointment = review.Corroborated.SingleOrDefault();
                restoredAppointment = appointment is not null &&
                    await graph.AcceptDilaJorfIdentityAsync(appointment, batch, clock.GetUtcNow().ToString("O"), token, restore: true);
            }
            var (_, restoredGovernment) =
                await graph.ReconcileHatvpGovernmentIdentitiesAsync(clock.GetUtcNow().ToString("O"), token, restoreId: id);
            return restoredAppointment || restoredGovernment > 0;
        }
        var candidates = await graph.FindSenateIdentityEvidenceAsync(token);
        var evidence = candidates.SingleOrDefault(candidate => candidate.CanonicalId == id);
        var restored = evidence is not null &&
            await graph.AcceptSenateIdentityAsync(evidence, clock.GetUtcNow().ToString("O"), token, restore: true);
        var (_, accepted) = await ReconcileHatvpAsync(token, restoreId: id);
        return restored || accepted > 0;
    }
}
