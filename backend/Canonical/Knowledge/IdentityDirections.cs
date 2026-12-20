namespace Demotrack.Canonical.Knowledge;

// A representative can have several aliases. An alias cannot itself
// represent another identity or have two distinct representatives.
internal sealed class IdentityDirections(HashSet<(Guid Root, Guid Alias)> links)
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

    internal bool Conflicts(Guid root, Guid alias) =>
        root == alias || _parents.Contains(root) || _roots.Contains(alias) || _parents[alias].Any(id => id != root);

    // Independent evidence takes priority. If both identities play both roles,
    // the stable source-identity UUID breaks the tie only for representation.
    internal (Guid Root, Guid Alias)? Orient(Guid? left, Guid? right, bool reciprocal)
    {
        if (left is not { } a || right is not { } b)
            return null;
        if (_roots.Contains(b) || reciprocal && !_roots.Contains(a) && b.CompareTo(a) < 0)
            (a, b) = (b, a);
        return Conflicts(a, b) ? null : (a, b);
    }
}
