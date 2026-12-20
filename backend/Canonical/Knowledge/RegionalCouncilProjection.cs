using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class RegionalCouncilProjection
{
    internal sealed record Witness(Guid Entity, long Observation, string Code, bool Authority,
        string Source, string Producer, string Sha256, string Url)
    {
        public bool IndependentOf(Witness peer) =>
            Entity != peer.Entity && Source != peer.Source && Producer != peer.Producer && Sha256 != peer.Sha256 &&
            Url != peer.Url && !string.IsNullOrWhiteSpace(Producer) && !string.IsNullOrWhiteSpace(peer.Producer) &&
            !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(peer.Url);
    }

    internal static async Task RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, ProjectionChange change,
        string operation, CancellationToken token)
    {
        var repository = new RegionalCouncilRepository(db, tx, token);
        var codes = await repository.LockAsync(change);
        if (codes.Length == 0)
            return;

        var affected = await repository.ObservationsAsync(codes);
        var current = await repository.WitnessesAsync(codes);
        await new IdentityDecisionRepository(db, tx).SaveAsync("exact_regional_council", affected,
            Resolve(current), operation, token);
    }

    // Independent publishers may corroborate the same register. Two different
    // entities competing for that council within a publisher require review.
    private static IEnumerable<IdentityDecision> Resolve(List<Witness> current)
    {
        var pairs = (from register in current
                     where register.Authority
                     join peer in current on register.Code equals peer.Code
                     where !peer.Authority && register.IndependentOf(peer)
                     select (register, peer)).ToList();
        var anchors = pairs.ToLookup(p => p.peer.Entity, p => p.register.Entity);
        var aliases = pairs.ToLookup(p => (p.register.Entity, p.peer.Source), p => p.peer.Entity);
        var registers = pairs.Select(p => p.register.Entity).ToHashSet();
        foreach (var (register, peer) in pairs)
        {
            var unique = !anchors.Contains(register.Entity) && !registers.Contains(peer.Entity)
                && anchors[peer.Entity].All(id => id == register.Entity)
                && aliases[(register.Entity, peer.Source)].All(id => id == peer.Entity);
            yield return new IdentityDecision(register.Entity, peer.Entity, register.Observation, peer.Observation,
                register.Code, unique ? "confirmed" : "ambiguous", peer.Source);
        }
    }
}
