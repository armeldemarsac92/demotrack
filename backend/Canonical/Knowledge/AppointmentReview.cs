using Npgsql;
using static Demotrack.Canonical.Knowledge.AppointmentRepository;

namespace Demotrack.Canonical.Knowledge;

internal sealed class AppointmentReview(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task<Guid[]> ApplyAsync(Guid[] owners)
    {
        var repository = new AppointmentRepository(db, tx, token);
        var reconciliation = new IdentityReconciliationRepository(db, tx, token);
        var claims = (await repository.ReadAsync(owners)).ToArray();
        var offices = claims.Where(c => c.Available).Select(c => c.Office).OfType<string>().Distinct().ToArray();
        if (offices.Length != 0)
            await reconciliation.RecheckAssignmentsAsync(offices);

        if (await reconciliation.ChangedAsync())
        {
            await reconciliation.RecheckAffectedCareersAsync();
            await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, ProjectionChange.Anchors, "deferred_recheck", token);
        }

        var results = new List<Result>();
        foreach (var group in claims.GroupBy(c => c.Dated))
        {
            var observations = group.Where(c => c.Dated || c.Office is not null)
                .Select(c => c.Observation).OfType<long>().Distinct().ToArray();
            var decisions = observations.Length == 0 ? [] : await repository.DecisionsAsync(observations, group.Key);
            var states = decisions.ToLookup(d => d.Observation);
            foreach (var evidence in group.GroupBy(c => (c.Claimant, c.Observation)))
            {
                var claim = evidence.First();
                var basis = claim.Dated ? "independent_appointment" : "document_reference";
                var outcome = Evaluate(claim, evidence.Any(c => c.HasUnmappedMention), states[claim.Observation.GetValueOrDefault()]);
                results.Add(new Result(claim.Claimant, claim.Observation, basis, outcome));
            }
        }
        await repository.SaveAsync(results.ToArray());

        return results.Where(r => r.Outcome is "missing_evidence" or "unmapped_assignment")
            .Select(r => r.Claimant).Distinct().ToArray();
    }

    private static string Evaluate(Claim claim, bool hasUnmappedMention, IEnumerable<Decision> decisions)
    {
        if (claim.Observation is null)
            return "missing_evidence";
        if (!claim.Available)
            return "inactive";
        if (claim.Dated)
        {
            if (!decisions.Any() || decisions.Any(d => !d.Supported))
                return "missing_evidence";
            if (decisions.Any(d => d.State == "ambiguous"))
                return "ambiguous";
        }
        else
        {
            if (decisions.Any(d => d.State == "confirmed" && !d.Supported))
                return "missing_evidence";
            // An act and a name locate a passage. Keep the claim pending if
            // either documentary role still lacks a typed assignment.
            if (hasUnmappedMention)
                return "unmapped_assignment";
            if (claim.Office is null)
                return claim.Cited ? "no_match" : "inactive";
        }
        if (decisions.Any(d => d.State == "confirmed" && d.Supported))
            return "corroborated";
        return decisions.Any(d => d.State == "ambiguous") ? "ambiguous" : "unconfirmed";
    }
}
