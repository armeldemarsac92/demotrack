using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Replaying a decision does not imply a new transition. Restore the missing
// index rows from all current witnesses, including other methods for the alias.
internal sealed class IdentityPublicationRepair(NpgsqlConnection db, NpgsqlTransaction tx)
{
    internal async Task RestoreMandatesAsync(Guid[] batches, CancellationToken token)
    {
        var ids = await new IdentityPublicationRepository(db, tx, token).MandatesAsync(batches);
        await RefreshAsync("dated_mandate", ids.ToArray(), token);
    }

    internal async Task RefreshAsync(string method, long[] affected, CancellationToken token)
    {
        if (affected.Length == 0)
            return;

        var repository = new IdentityPublicationRepository(db, tx, token);
        var aliases = await repository.AliasesAsync(method, affected);
        if (aliases.Length == 0)
            return;

        var expected = await repository.SupportedAsync(aliases);
        var targets = aliases.ToHashSet();
        // Include both the former and the new component. Removing one edge
        // can also break a cycle for members outside the current delivery.
        var seeds = aliases.Concat(expected.Select(l => l.Root)).Distinct().ToArray();
        var links = await repository.ComponentAsync(seeds);
        var neighbors = links.SelectMany(l => new[] { l.Alias, l.Root }).Except(targets).ToArray();
        var removed = links.Where(l => targets.Contains(l.Alias) && !expected.Contains(l)).ToArray();
        var added = expected.Except(links).ToArray();
        links.ExceptWith(removed);
        links.UnionWith(added);

        // Only the requested aliases were rechecked against their evidence.
        var anchors = Anchors(links);
        var repaired = anchors.Where(a => targets.Contains(a.Alias)).ToArray();
        var orphaned = aliases.Except(repaired.Select(a => a.Alias)).ToArray();
        await repository.ApplyAsync(removed, added, orphaned, repaired);
        if (neighbors.Length > 0)
            await repository.UpdateCycleFlagsAsync(neighbors, anchors.Where(a => a.CanFormCycle).Select(a => a.Alias).ToArray());
    }

    internal static PublicationAnchor[] Anchors(IEnumerable<PublicationLink> links)
    {
        var pairs = links.Select(l => (l.Alias, l.Root)).Distinct().ToArray();
        var parents = pairs.ToLookup(p => p.Alias, p => p.Root);
        var cyclic = CyclicMembers(parents, pairs.ToLookup(p => p.Root, p => p.Alias));
        return parents.Select(group => new PublicationAnchor(group.Key,
            group.Count() == 1 ? group.First() : null, cyclic.Contains(group.Key))).ToArray();
    }

    // Kosaraju's two passes identify strongly connected components without
    // enumerating every possible path or relying on the depth of the call stack.
    private static HashSet<Guid> CyclicMembers(ILookup<Guid, Guid> parents, ILookup<Guid, Guid> children)
    {
        var visited = new HashSet<Guid>();
        var order = new Stack<Guid>();
        var path = new Stack<(Guid Id, bool Returning)>();
        foreach (var group in parents)
        {
            path.Push((group.Key, false));
            while (path.TryPop(out var entry))
            {
                if (entry.Returning)
                    order.Push(entry.Id);
                else if (visited.Add(entry.Id))
                {
                    path.Push((entry.Id, true));
                    foreach (var next in parents[entry.Id])
                        path.Push((next, false));
                }
            }
        }

        visited.Clear();
        var cyclic = new HashSet<Guid>();
        var component = new List<Guid>();
        foreach (var start in order)
        {
            if (!visited.Add(start))
                continue;
            component.Clear();
            component.Add(start);
            for (var i = 0; i < component.Count; i++)
                foreach (var next in children[component[i]])
                    if (visited.Add(next))
                        component.Add(next);
            if (component.Count > 1 || parents[start].Contains(start))
                cyclic.UnionWith(component);
        }
        return cyclic;
    }
}
