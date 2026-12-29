namespace Demotrack.Core.Build;

// Les mentions d'organismes déjà réunies, et pourquoi. Deux mentions séparées à la main ne se rejoignent jamais.
internal sealed class OrganizationGroups
{
    private readonly List<int>[] of;
    private readonly string?[] reasons;
    private readonly bool[] established;
    private readonly ILookup<int, int> separated;

    internal OrganizationGroups(IReadOnlyList<Organization> mentions, Overrides overrides)
    {
        var index = mentions.Select((m, i) => (m.Id, i)).ToDictionary(m => m.Id, m => m.i);
        of = [.. mentions.Select((_, i) => new List<int> { i })];
        reasons = new string?[mentions.Count];
        established = new bool[mentions.Count];
        separated = Known(overrides.Separated).SelectMany(p => new[] { p, (First: p.Second, Second: p.First) }).ToLookup(p => p.First, p => p.Second);
        foreach (var (first, second) in Known(overrides.Joined))
            Join([first, second], "décision manuelle", true);

        IEnumerable<(int First, int Second)> Known(IEnumerable<(Guid First, Guid Second)> pairs) =>
            pairs.Where(p => index.ContainsKey(p.First) && index.ContainsKey(p.Second)).Select(p => (index[p.First], index[p.Second]));
    }

    internal List<int> Of(int mention) => of[mention];
    internal IEnumerable<List<int>> All => of.Distinct();
    internal string? Reason(int mention) => reasons[mention];
    internal bool IsEstablished(int mention) => established[mention];

    internal void Join(int[] members, string reason, bool certain)
    {
        foreach (var i in members.Skip(1))
        {
            var (kept, added) = (of[members[0]], of[i]);
            if (kept != added)
            {
                if (added.Any(a => separated[a].Any(b => of[b] == kept)))
                    continue;
                kept.AddRange(added);
                foreach (var a in added)
                    of[a] = kept;
            }
            foreach (var linked in new[] { members[0], i })
                (reasons[linked], established[linked]) = (certain && !established[linked] ? reason : reasons[linked] ?? reason, established[linked] || certain);
        }
    }
}
