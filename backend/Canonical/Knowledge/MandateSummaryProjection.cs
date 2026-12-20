using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class MandateSummaryProjection
{
    internal sealed record Witness(Guid Entity, Guid Batch, long Observation, long Holder, long Employer,
        string Name, string GivenName, string FamilyName, string Chamber, bool Summary, DateTime? Starts, DateTime? Ends,
        string? StartPrecision, string? EndPrecision, string Status, bool Conflict, bool PublicProof, bool Withdrawn,
        string Source, long Document, string Producer, string Sha256, string Url)
    {
        internal bool Eligible => PublicProof && !Withdrawn && !Conflict && Status == "ended" && Starts is not null && Ends is not null &&
            Starts <= Ends && !string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(GivenName) &&
            !string.IsNullOrWhiteSpace(FamilyName) && !string.IsNullOrWhiteSpace(Producer) && !string.IsNullOrWhiteSpace(Url);

        internal bool IndependentOf(Witness peer) => Entity != peer.Entity && Source != peer.Source && Producer != peer.Producer &&
            Sha256 != peer.Sha256 && Url != peer.Url;

        internal bool SameHolderAndChamber(Witness peer) => Chamber == peer.Chamber &&
            SameName(GivenName, peer.GivenName) && SameName(FamilyName, peer.FamilyName);
    }

    internal sealed record Support(long ClaimObservationId, long DecisionObservationId, long CanonicalObservationId,
        long AliasObservationId, long RegisterOrganizationId, long SummaryOrganizationId, long[] SupportIds);

    internal static async Task RecoverAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var batches = await new MandateSummaryRepository(db, tx, token).TakeRecoveryBatchesAsync();
        if (batches.Length != 0)
            await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, new ProjectionChange(batches), "rebuild_repair", token);
        await tx.CommitAsync(token);
    }

    internal static async Task RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, ProjectionChange change,
        string operation, CancellationToken token)
    {
        var repository = new MandateSummaryRepository(db, tx, token);
        var names = await repository.LockAsync(change);
        if (names.Length == 0)
            return;

        var current = await repository.WitnessesAsync(names);
        var decisions = new IdentityDecisionRepository(db, tx);
        var pairs = await ResolveAsync(current, decisions, token);
        var affected = (await repository.PreviousObservationsAsync(names))
            .Concat(pairs.SelectMany(p => new[] { p.Decision.ClaimObservationId, p.Decision.DecisionObservationId })).Distinct().ToArray();
        if (affected.Length == 0)
            return;

        await repository.SaveSupportsAsync(pairs.Select(p => p.Proof));
        await decisions.SaveAsync("mandate_summary", affected, pairs.Select(p => p.Decision), operation, token);
    }

    private static async Task<(IdentityDecision Decision, Support Proof)[]> ResolveAsync(List<Witness> current,
        IdentityDecisionRepository decisions, CancellationToken token)
    {
        // Every term in the register must be coherent. The two outer bounds
        // corroborate the summary without inferring continuous exercise.
        var registers = current.Where(w => !w.Summary).GroupBy(w => (w.Batch, w.Holder, w.Employer))
            .Where(terms => terms.All(w => w.Eligible && w.StartPrecision == "day" && w.EndPrecision == "day") &&
                            terms.Select(w => w.Document).Distinct().Count() == 1)
            .Select(terms => terms.OrderBy(w => w.Starts).ThenBy(w => w.Observation).ToArray()).ToArray();
        var summaries = current.Where(w => w.Summary && w.Eligible).ToLookup(w => w.Name);
        var pairs = (from terms in registers
                     let first = terms[0]
                     let lastEnd = terms.Max(w => w.Ends)!.Value
                     from summary in summaries[first.Name]
                     where first.IndependentOf(summary) && first.SameHolderAndChamber(summary) &&
                           Contains(summary.Starts!.Value, summary.StartPrecision, first.Starts!.Value) &&
                           Contains(summary.Ends!.Value, summary.EndPrecision, lastEnd)
                     select (first, summary, terms)).ToArray();
        // The independently established identities compete, while every admissible
        // pair of observations retains its own decision and documentary support.
        var ids = pairs.SelectMany(p => new[] { p.first.Entity, p.summary.Entity }).Distinct().ToArray();
        var anchors = await decisions.AnchorsAsync(ids, token);
        var roots = ids.ToDictionary(id => id, anchors.Root);
        var compatible = pairs.Select(p => (p.first, p.summary, p.terms,
            Canonical: roots[p.first.Entity], Alias: roots[p.summary.Entity]))
            .Where(p => p.Canonical is null || p.Canonical != p.Alias).ToArray();
        var roles = compatible.Select(p => (p.Canonical, p.Alias)).ToHashSet();
        // An identity can supply both a register entry and a summary. Count
        // distinct neighbors in either role, never the number of supporting rows.
        var neighbors = roles.Concat(roles.Select(p => (p.Alias, p.Canonical))).Distinct().ToLookup(p => p.Item1);
        return compatible.Select(p =>
        {
            var (first, summary, terms, root, alias) = p;
            var direction = anchors.Orient(root, alias, roles.Contains((alias, root)));
            var unique = direction.HasValue && neighbors[root].Count() == 1 && neighbors[alias].Count() == 1;
            // Keep the register and the summary in their documentary roles,
            // regardless of which identity is the established representative.
            var decision = new IdentityDecision(direction?.Root ?? first.Entity, direction?.Alias ?? summary.Entity,
                first.Observation, summary.Observation, "", unique ? "confirmed" : "ambiguous", first.Name);
            var proof = new Support(first.Observation, summary.Observation, first.Holder, summary.Holder, first.Employer, summary.Employer,
                [.. terms.Select(w => w.Observation), first.Employer, summary.Employer, summary.Observation]);
            return (decision, proof);
        }).ToArray();
    }

    private static bool SameName(string left, string right) =>
        string.Equals(left.Trim().Normalize(), right.Trim().Normalize(), StringComparison.OrdinalIgnoreCase);

    private static bool Contains(DateTime boundary, string? precision, DateTime day) => precision switch
    {
        "day" => boundary == day,
        "month" => boundary.Year == day.Year && boundary.Month == day.Month,
        "year" => boundary.Year == day.Year,
        _ => false
    };
}
