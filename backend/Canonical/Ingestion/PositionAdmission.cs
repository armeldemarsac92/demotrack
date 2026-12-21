namespace Demotrack.Canonical.Ingestion;

internal sealed record PriorPosition(long ObservationId, string RoleKey, string Title, string Organization,
    string? Start, string? End, long DocumentId, string Sha256, string? InputSha256)
{
    internal DocumentApproval? Approval => InputSha256 is null ? null : new(DocumentId, Sha256, InputSha256);
}

// Verification establishes what the new document says. Admission also
// requires resolving any dependency on an already published exercise.
internal static class PositionAdmission
{
    private const int MaximumTargets = 20;

    // Transport failures leave the individual question in the analysis queue.
    // A caller cancellation, a storage failure or a missing permission is never retried here.
    internal static async Task<T?> ReadIndependentAsync<T>(Func<Task<T?>> read, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return await read();
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    internal static bool MayShareWords(CitedSpan[] occurrences, CitedSpan[] alternatives) =>
        occurrences.Length == 0 || alternatives.Length == 0 || alternatives.Any(candidate => occurrences.Any(candidate.Overlaps));

    // Apply the ambiguity limit to each mention, never to the career. An
    // elliptical correction has no proposed exercise, so search every batch.
    internal static PositionRelationProposal[] Questions(PriorPosition[] history, PositionRelationProposal[] proposals)
    {
        if (history.Length <= MaximumTargets)
            return proposals;
        var counts = proposals.Select(p => (Proposal: p, Targets: history.Where(h => DependsOn(h, p))
            .Select(h => h.ObservationId).Distinct().Take(MaximumTargets + 1).Count())).ToArray();
        if (counts.All(c => c.Targets <= MaximumTargets))
            return proposals;
        return counts.Where(c => c.Targets is > 0 and <= MaximumTargets).Select(c => c.Proposal).ToArray();
    }

    internal static IEnumerable<PriorPosition[]> Batches(PriorPosition[] history, PositionRelationProposal[] proposals)
    {
        // Keep short requests and their cached answers stable. On longer careers
        // start with compatible periods and still inspect the rest for references
        // that specify no full position in the current document.
        if (history.Length <= MaximumTargets)
            return history.Chunk(MaximumTargets);
        return history.GroupBy(h => proposals.Any(p => DependsOn(h, p)))
            .OrderByDescending(group => group.Key).SelectMany(group => group.Chunk(MaximumTargets));
    }

    internal static bool DependsOn(PriorPosition prior, PositionRelationProposal proposal)
    {
        if (prior.End is not null && proposal.Debut is not null && PositionVerification.After(proposal.Debut, prior.End) ||
            proposal.Fin is not null && prior.Start is not null && PositionVerification.After(prior.Start, proposal.Fin))
            return false;
        var role = ObservationNames.Normalize(prior.Title) == ObservationNames.Normalize(proposal.Fonction);
        var employer = ObservationNames.Normalize(prior.Organization) == ObservationNames.Normalize(proposal.Organisme);
        if (role && employer && prior.Start == proposal.Debut && prior.End == proposal.Fin)
            return false;
        return role || employer;
    }

    // Two well-formed responses can both omit a historical exercise. Count the
    // candidates each reader addressed, not just the lines they returned.
    internal static IEnumerable<PriorPosition> Unreviewed(PriorPosition[] history, int offset,
        PositionRelationAssessment[] assessments) => Missing(history, offset, assessments, requireValid: true);

    // A rejected citation blocks a dependent correction but is not an
    // unanswered question. It must not schedule an identical paid request.
    internal static IEnumerable<PriorPosition> Omitted(PriorPosition[] history, int offset,
        PositionRelationAssessment[] assessments, PositionRelationProposal[] proposals)
    {
        var changes = assessments.Where(a => a.Rectification is not null).Select(a => a.Premiere.Single().Jugement).ToArray();
        foreach (var prior in Missing(history, offset, assessments, requireValid: false))
        {
            // A proposed end in 2013 cannot amend an exercise beginning in
            // 2020. Do not retry a question the attested dates already settle.
            if (changes.Length == 0 || changes.Any(c => CouldTarget(prior, c)) || proposals.Any(p => DependsOn(prior, p)))
                yield return prior;
        }
    }

    private static IEnumerable<PriorPosition> Missing(PriorPosition[] history, int offset,
        PositionRelationAssessment[] assessments, bool requireValid)
    {
        bool Counts(PositionRelationReading reading) => !requireValid || reading.Motif is null;
        // A stored supplement ends automatic retries for its own reading.
        // Only a valid judgment can remove the objection to publication.
        var first = assessments.Where(a => a.Premiere.Any(Counts) || !requireValid && a.FirstSupplement.HasValue)
            .Select(a => a.Candidat).ToHashSet();
        var second = assessments.Where(a => a.Seconde.Any(Counts) || !requireValid && a.SecondSupplement.HasValue)
            .Select(a => a.Candidat).ToHashSet();
        return history.Where((_, i) => !first.Contains(offset + i + 1) || !second.Contains(offset + i + 1));
    }

    // An explicit abstention completes a question but does not disprove
    // an earlier decision. Competing, supported claims can supersede it.
    internal static bool Conclusive(PositionRelationAssessment item) =>
        item.Verdict is "rectification" or "contradiction" or "repetition" or "nouvel_exercice" ||
        item.ConfirmedCompetition;

    // Both readings of one batch can agree while another batch contains the
    // same target. Never infer the missing candidate's identity or period
    // from the wording of a designation in a different batch.
    internal static PositionRelationAssessment Resolve(PositionRelationAssessment item, PositionRelationAssessment[] readings,
        PriorPosition[] unavailable, PositionRelationProposal[] proposals, bool pendingHistory = false)
    {
        var result = PositionRelation.Arbitrate(item, readings, proposals);
        if (pendingHistory && result.Rectification is not null)
            return result with { Verdict = null, Rectification = null, Motif = "coverage-pending" };
        if (result.Rectification is null || unavailable.Length == 0)
            return result;

        var judgment = result.Premiere.Single().Jugement;
        return unavailable.Any(prior => CouldTarget(prior, judgment))
            ? result with { Verdict = null, Rectification = null, Motif = "couverture incomplète" } : result;
    }

    private static bool CouldTarget(PriorPosition prior, PositionRelationJudgment change)
    {
        // The missing reading could use the very same designation without
        // linking it to any current proposal. Only the explicit change counts.
        var start = change.Debut?.Valeur ?? prior.Start;
        var end = change.Fin?.Valeur ?? prior.End;
        return start is null || end is null || !PositionVerification.After(start, end);
    }

    internal static bool Hold(PriorPosition prior, PositionRelationProposal proposal,
        PositionRelationAssessment? assessment, bool available)
    {
        // A single anchored objection suffices to contest even an apparently
        // separate period. A replacement has its own admission and evidence.
        if (assessment is not null && assessment.Premiere.Concat(assessment.Seconde).Any(r =>
            r.Motif is null && r.Jugement.Verdict is "rectification" or "contradiction"))
            return true;
        if (!DependsOn(prior, proposal))
            return false;
        if (!available || assessment?.Motif is not null)
            return true;
        return assessment?.Verdict switch
        {
            "nouvel_exercice" => false,
            "repetition" => Covers(prior.Start, proposal.Debut) && Covers(prior.End, proposal.Fin) &&
                (prior.Start != proposal.Debut || prior.End != proposal.Fin),
            _ => true
        };
    }

    internal static bool Covers(string? prior, string? incoming) =>
        incoming is null || prior == incoming || prior?.StartsWith(incoming + "-", StringComparison.Ordinal) == true;
}
