namespace Demotrack.Canonical.Knowledge;

// Anchor rows already represent live judgments independent of the documentary
// methods under consideration. Multiple proofs of one pair count only once.
internal sealed class IndependentIdentityAnchors(HashSet<(Guid Root, Guid Alias)> links)
{
    internal HashSet<(Guid Root, Guid Alias)> Links { get; } = links;
    private readonly ILookup<Guid, Guid> _parents = links.ToLookup(pair => pair.Alias, pair => pair.Root);
    private readonly HashSet<Guid> _roots = links.Select(pair => pair.Root).ToHashSet();

    internal Guid? Root(Guid id)
    {
        if (!_parents.Contains(id))
            return id;
        if (_roots.Contains(id) || _parents[id].ToArray() is not [var single] || _parents.Contains(single))
            return null;
        return single;
    }

    // Keep an independently established representative. Two existing
    // groups cannot be flattened by a single new pair.
    internal (Guid Root, Guid Alias)? Orient(Guid? left, Guid? right)
    {
        if (left is not { } a || right is not { } b || a == b || _parents.Contains(a) || _parents.Contains(b))
            return null;
        if (!_roots.Contains(b))
            return (a, b);
        return _roots.Contains(a) ? null : (b, a);
    }
}
