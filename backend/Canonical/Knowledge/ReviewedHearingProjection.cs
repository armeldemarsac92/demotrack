using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class ReviewedHearingProjection
{
    internal const string Method = "reviewed_assembly_hearing_split";

    internal sealed record Witness(long DocumentId, Guid HearingReviewId, Guid AttemptId, string ReferenceId,
        long ObservationId, Guid PersonId, string HolderName, string Organization, int Ordinal);

    internal static async Task RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, ProjectionChange change, string operation,
        CancellationToken token)
    {
        var repository = new ReviewedHearingRepository(db, tx, token);
        var supports = await repository.LockAsync(change);
        if (supports.Length == 0)
            return;

        var witnesses = await repository.WitnessesAsync(supports);
        var pairs = witnesses.GroupBy(w => (w.DocumentId, w.HearingReviewId, w.AttemptId, w.ReferenceId))
            .Select(g => g.OrderBy(w => w.PersonId).ToArray())
            .Where(g => g is [var first, var second] && first.PersonId != second.PersonId &&
                first.HolderName == second.HolderName && first.Organization != second.Organization && first.Ordinal != second.Ordinal)
            .Select(g => (Anchor: g[0], Alias: g[1])).ToArray();

        // Two reviewed lines cannot authorize overlapping groups of different members.
        var members = pairs.SelectMany(p => new[] { (p.Anchor.PersonId, p.Alias.PersonId), (p.Alias.PersonId, p.Anchor.PersonId) })
            .ToLookup(p => p.Item1, p => p.Item2);
        var anchors = await repository.AnchorsAsync(members.Select(g => g.Key).ToArray());
        var oriented = pairs.Select(p =>
        {
            var (first, second) = p;
            // The common review justifies these exact two people. A third
            // representative cannot replace either of the reviewed witnesses.
            var direction = anchors.Orient(first.PersonId, second.PersonId, reciprocal: true);
            if (direction?.Root == second.PersonId)
                (first, second) = (second, first);
            var ambiguous = direction is null || members[first.PersonId].Any(id => id != second.PersonId) ||
                members[second.PersonId].Any(id => id != first.PersonId);
            return (Anchor: first, Alias: second, Ambiguous: ambiguous);
        }).ToArray();
        var excluded = await repository.ExcludedAsync(oriented.Where(p => !p.Ambiguous)
            .Select(p => (p.Anchor.PersonId, p.Alias.PersonId)).Distinct().ToArray());
        var decisions = oriented.Select(p =>
        {
            var (anchor, alias, ambiguous) = p;
            return new IdentityDecision(anchor.PersonId, alias.PersonId, anchor.ObservationId, alias.ObservationId,
                anchor.ReferenceId, ambiguous || excluded.Contains((anchor.PersonId, alias.PersonId)) ? "ambiguous" : "confirmed",
                alias.PersonId.ToString());
        }).ToArray();

        var previous = await repository.PreviousObservationsAsync(supports);
        var affected = previous.Concat(decisions.SelectMany(d => new[] { d.ClaimObservationId, d.DecisionObservationId })).Distinct().ToArray();
        if (affected.Length != 0)
            await new IdentityDecisionRepository(db, tx).SaveAsync(Method, affected, decisions, operation, token);
    }
}
