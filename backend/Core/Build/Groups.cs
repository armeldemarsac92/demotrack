namespace Demotrack.Core.Build;

// Les mentions déjà réunies, et ce qui interdit d'en réunir d'autres.
internal sealed class Groups
{
    private const int LongestCareer = 60;

    private sealed class Group
    {
        internal List<int> Members = [];
        internal Dictionary<string, string> Identifiers = new(StringComparer.Ordinal);
        internal HashSet<DateOnly> Births = [];
        internal HashSet<int> Separated = [];
        internal int First = int.MaxValue, Last = int.MinValue;
    }

    private readonly Group[] of;
    private readonly string?[] reasons;

    internal Groups(IReadOnlyList<Candidate> candidates, Overrides overrides)
    {
        of = [.. candidates.Select((c, i) =>
        {
            var group = new Group { Members = [i], First = c.FirstYear ?? int.MaxValue, Last = c.LastYear ?? int.MinValue };
            foreach (var identifier in c.Identifiers)
                group.Identifiers.TryAdd(identifier.Authority, identifier.Value);
            if (c.Birth is { } birth)
                group.Births.Add(birth);
            return group;
        })];
        reasons = new string?[candidates.Count];

        var index = candidates.Select((c, i) => (c.Id, i)).ToDictionary(c => c.Id, c => c.i);
        foreach (var (first, second) in overrides.Separated)
            if (index.TryGetValue(first, out var a) && index.TryGetValue(second, out var b))
            {
                of[a].Separated.Add(b);
                of[b].Separated.Add(a);
            }

        // L'ordre compte seulement quand deux liens se contredisent : le plus sûr passe d'abord.
        foreach (var (first, second) in overrides.Joined)
            if (index.TryGetValue(first, out var a) && index.TryGetValue(second, out var b))
                Link([a, b], "décision manuelle", imposed: true);
        LinkBy(c => c.Identifiers.Select(i => $"{i.Authority} {i.Value}"), key => $"même identifiant officiel ({key})");
        LinkBy(c => c.Record is null ? [] : [c.Record], _ => "même enregistrement de la source");
        LinkBy(c => c.Name is null ? [] : c.Acts.SelectMany(act => c.Name.Families.Select(f => $"{act} {c.Name.First} {f.Key}")),
            key => $"même nom dans le texte officiel {key.Split(' ')[0].Replace('_', ' ')}");
        LinkByStart();

        // Deux personnes du même nom citées par une seule pièce : rien ne dit laquelle est dans l'autre pièce.
        void LinkByStart()
        {
            foreach (var same in candidates.SelectMany((c, i) => c.Name is null ? [] : c.Starts.SelectMany(s =>
                    c.Name.Families.Select(f => (Key: $"{c.Name.First} {f.Key} {s.Office}", s.Piece, Mention: i)))).GroupBy(s => s.Key))
                if (same.ToLookup(s => s.Piece, s => of[s.Mention]) is { Count: > 1 } pieces && pieces.All(p => p.Distinct().Count() == 1))
                    Link([.. same.Select(s => s.Mention).Distinct()], "même fonction, commencée le même jour");
        }

        void LinkBy(Func<Candidate, IEnumerable<string>> keys, Func<string, string> reason)
        {
            foreach (var same in candidates.SelectMany((c, i) => keys(c).Select(key => (key, i))).GroupBy(k => k.key, k => k.i))
                Link([.. same], reason(same.Key));
        }

        void Link(int[] members, string reason, bool imposed = false)
        {
            for (var j = 1; j < members.Length; j++)
                foreach (var i in members[..j].DistinctBy(m => of[m]).ToArray())
                    if (of[i] == of[members[j]] || TryJoin(i, members[j], certain: true, imposed))
                    {
                        reasons[i] ??= reason;
                        reasons[members[j]] ??= reason;
                    }
        }
    }

    // Pourquoi cette mention tient à une autre par un lien certain. Vide sinon.
    internal string? Reason(int i) => reasons[i];

    internal IReadOnlyList<int> Members(int i) => of[i].Members;

    // Chaque groupe une fois, dans l'ordre de sa première mention.
    internal IEnumerable<IReadOnlyList<int>> All() => of.Distinct().Select(g => g.Members);

    // Une décision manuelle passe outre une date de naissance mal saisie, jamais deux identifiants officiels différents.
    internal bool Forbidden(int i, int j, bool certain = false, bool imposed = false)
    {
        var (a, b) = (of[i], of[j]);
        return a.Identifiers.Any(id => b.Identifiers.TryGetValue(id.Key, out var other) && other != id.Value)
            || !imposed && a.Births.Count > 0 && b.Births.Count > 0 && !a.Births.SetEquals(b.Births)
            || a.Separated.Overlaps(b.Members)
            || !certain && Math.Max(a.Last, b.Last) - (long)Math.Min(a.First, b.First) > LongestCareer && a.First != int.MaxValue && b.First != int.MaxValue;
    }

    internal bool TryJoin(int i, int j, bool certain = false, bool imposed = false)
    {
        var (a, b) = (of[i], of[j]);
        if (a == b || Forbidden(i, j, certain, imposed))
            return a == b;
        if (b.Members[0] < a.Members[0])
            (a, b) = (b, a);
        a.Members = [.. a.Members.Concat(b.Members).Order()];
        foreach (var (authority, value) in b.Identifiers)
            a.Identifiers.TryAdd(authority, value);
        a.Births.UnionWith(b.Births);
        a.Separated.UnionWith(b.Separated);
        (a.First, a.Last) = (Math.Min(a.First, b.First), Math.Max(a.Last, b.Last));
        foreach (var member in b.Members)
            of[member] = a;
        return true;
    }
}
