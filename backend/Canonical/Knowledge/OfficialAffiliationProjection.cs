using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class OfficialAffiliationProjection
{
    internal const string Method = "official_position_affiliation";

    internal sealed record Witness(Guid Entity, long Observation, string Name, string Institution, string Title,
        bool Reference, string Source, string Scope, string Producer, string Sha256, string Url, DateTime? AttestedOn, long? ArchivedReference = null)
    {
        internal bool Corroborates(Witness mention) => Reference && !mention.Reference && Entity != mention.Entity &&
            Source != mention.Source && Producer != mention.Producer && Sha256 != mention.Sha256 && Url != mention.Url &&
            AttestedOn is { } referenceOn && mention.AttestedOn is { } hearingOn && Math.Abs((referenceOn - hearingOn).Days) <= 31;
    }

    internal static async Task RecoverAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        if (await RefreshAsync(db, tx, null, "rebuild_repair", token))
            await ReviewedHearingProjection.RefreshAsync(db, tx, ProjectionChange.Anchors, "rebuild_repair", token);
        await tx.CommitAsync(token);
    }

    internal static async Task<bool> RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, ProjectionChange? change,
        string operation, CancellationToken token)
    {
        var repository = new OfficialAffiliationRepository(db, tx, token);
        var names = await repository.LockAsync(change);
        if (names.Length == 0)
            return false;

        var waiting = await repository.PendingAsync(names);
        var ready = names.Except(waiting).ToArray();
        if (ready.Length != 0)
        {
            var witnesses = await repository.WitnessesAsync(ready);
            var decisions = await ResolveAsync(witnesses, repository);
            // Every old mention for the affected names may be the endpoint of a
            // superseded decision. Only hearing affiliations belong to this projection.
            var affected = await repository.MentionsAsync(ready);
            if (affected.Length != 0)
                await new IdentityDecisionRepository(db, tx).SaveAsync(Method, affected, decisions, operation, token);
        }
        await repository.SavePendingAsync(ready, waiting);
        return ready.Length != 0;
    }

    private static async Task<IdentityDecision[]> ResolveAsync(List<Witness> witnesses, OfficialAffiliationRepository repository)
    {
        var pairs = (from reference in witnesses.Where(w => w.Reference)
                     join mention in witnesses.Where(w => !w.Reference) on (reference.Name, reference.Institution, reference.Title)
                         equals (mention.Name, mention.Institution, mention.Title)
                     where reference.Corroborates(mention)
                     select (reference, mention)).ToArray();
        var independent = await repository.AnchorsAsync(pairs.SelectMany(p => new[] { p.reference.Entity, p.mention.Entity }).Distinct().ToArray());
        var directions = new IdentityDirections(independent
            .Concat(pairs.Select(p => (p.reference.Entity, p.mention.Entity))).ToHashSet());
        var claimants = pairs.ToLookup(p => (p.reference.Entity, p.mention.Scope), p => p.mention.Entity);

        return pairs.Select(p =>
        {
            var (reference, mention) = p;
            var unique = (mention.ArchivedReference is null || mention.ArchivedReference == reference.Observation) &&
                !directions.Conflicts(reference.Entity, mention.Entity) &&
                claimants[(reference.Entity, mention.Scope)].All(id => id == mention.Entity);
            return new IdentityDecision(reference.Entity, mention.Entity, reference.Observation, mention.Observation,
                "", unique ? "confirmed" : "ambiguous", mention.Scope);
        }).ToArray();
    }
}
