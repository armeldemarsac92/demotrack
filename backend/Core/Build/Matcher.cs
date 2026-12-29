namespace Demotrack.Core.Build;

// Une mention dans sa fiche. Score vide : lien certain, ou mention de référence.
internal sealed record Member(Guid Mention, bool Established, double? Score, string[] Reasons);

// Deux fiches, par leur rang, qui pourraient être la même personne, sans que ce soit assez probable pour les réunir.
internal sealed record Homonym(int First, int Second, double Score, string Reason);

internal sealed record Matching(Member[][] Cards, Homonym[] Homonyms, int Names)
{
    // Une fiche est établie quand toutes ses mentions le sont.
    internal static bool IsEstablished(Member[] card) => card.All(m => m.Established);
}

// Réunit les mentions en fiches. Fonction pure : ni base, ni horloge, ni nom de source.
internal static class Matcher
{
    // ln(0,90 / 0,10) et ln(0,99 / 0,01).
    private const double Probable = 2.1972245773362196;
    private const double Established = 4.59511985013459;

    internal static Matching Run(IReadOnlyList<Candidate> candidates, Func<string, string, double> frequency, Overrides overrides, Weights? weights = null)
    {
        // L'ordre reçu ne compte pas.
        candidates = [.. candidates.OrderBy(c => c.Id)];
        var groups = new Groups(candidates, overrides);
        var names = candidates.Where(c => c.Name is not null).Select(c => (c.Name!.First, c.Name.Families[0].Key)).Distinct().Count();
        var words = candidates.SelectMany(c => c.Words).CountBy(w => w).ToDictionary(w => w.Key, w => (double)w.Value / candidates.Count);
        var score = new Score(frequency, names, weights, words);
        var certain = candidates.Select((_, i) => groups.Members(i)).ToArray();

        var homonyms = new List<Homonym>();
        foreach (var block in Blocks(candidates, groups, score))
            homonyms.AddRange(Cluster(block, candidates, groups, score));
        var cards = groups.All().ToArray();
        var rank = cards.SelectMany((card, position) => card.Select(i => (i, position))).ToDictionary(c => c.i, c => c.position);
        return new([.. cards.Select(card => Level(card, candidates, groups, certain, score))],
            [.. homonyms.Select(h => h with { First = rank[h.First], Second = rank[h.Second] })], names);
    }

    // Les groupes qui partagent un nom, de proche en proche : une personne peut avoir un nom de naissance et un nom d'usage.
    private static IEnumerable<int[]> Blocks(IReadOnlyList<Candidate> candidates, Groups groups, Score score)
    {
        var roots = groups.All().Select(g => g[0]).ToArray();
        var parent = roots.ToDictionary(r => r);
        var byName = new Dictionary<(string, string), int>();
        foreach (var root in roots)
            foreach (var name in groups.Members(root).Select(i => candidates[i].Name).OfType<Name>())
                foreach (var family in name.Families)
                    if (byName.TryGetValue((name.First, family.Key), out var other))
                        parent[Find(root)] = Find(other);
                    else
                        byName.Add((name.First, family.Key), root);

        // Un nom proche ne suffit pas : sans autre indice, il relierait de proche en proche des milliers de noms.
        var byNearKey = candidates.SelectMany((c, i) => c.Name is null ? []
                : c.Name.Families.SelectMany(f => Names.NearKeys(f)).Distinct().Select(key => (Key: (c.Name.First, key), i)))
            .GroupBy(k => k.Key, k => k.i);
        foreach (var close in byNearKey.Select(g => g.ToArray()).Where(g => g.Length > 1))
            for (var x = 0; x < close.Length; x++)
                for (var y = x + 1; y < close.Length; y++)
                    if (Find(groups.Members(close[x])[0]) is var a && Find(groups.Members(close[y])[0]) is var b && a != b
                        && score.Total(candidates[close[x]], candidates[close[y]]) > 0)
                        parent[a] = b;
        return roots.GroupBy(Find).Where(b => b.Count() > 1).Select(b => b.ToArray());

        int Find(int i)
        {
            while (parent[i] != i)
                i = parent[i] = parent[parent[i]];
            return i;
        }
    }

    // Lien moyen : réunir les deux groupes les plus proches tant que leur score moyen dépasse le seuil.
    // Rend les paires de groupes restées entre une chance sur deux et neuf sur dix.
    private static IEnumerable<Homonym> Cluster(int[] roots, IReadOnlyList<Candidate> candidates, Groups groups, Score score)
    {
        var n = roots.Length;
        var sizes = roots.Select(r => groups.Members(r).Count).ToArray();
        var mean = new double[n, n];
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
                mean[i, j] = mean[j, i] = groups.Members(roots[i]).Sum(a => groups.Members(roots[j]).Sum(b => Pair(candidates[a], candidates[b], score)))
                    / (sizes[i] * sizes[j]);

        var active = Enumerable.Range(0, n).ToList();
        while (true)
        {
            var (best, a, b) = (Probable, -1, -1);
            for (var x = 0; x < active.Count; x++)
                for (var y = x + 1; y < active.Count; y++)
                    if (mean[active[x], active[y]] > best && !groups.Forbidden(roots[active[x]], roots[active[y]]))
                        (best, a, b) = (mean[active[x], active[y]], active[x], active[y]);
            if (a < 0)
                break;
            groups.TryJoin(roots[a], roots[b]);
            foreach (var k in active)
                if (k != a && k != b)
                    mean[a, k] = mean[k, a] = (mean[a, k] * sizes[a] + mean[b, k] * sizes[b]) / (sizes[a] + sizes[b]);
            sizes[a] += sizes[b];
            active.Remove(b);
        }

        for (var x = 0; x < active.Count; x++)
            for (var y = x + 1; y < active.Count; y++)
                if (mean[active[x], active[y]] is >= 0 and var value && !groups.Forbidden(roots[active[x]], roots[active[y]]) && Kin(roots[active[x]], roots[active[y]]) is { } kin)
                    yield return new(roots[active[x]], roots[active[y]], value, $"{kin}, sans indice suffisant pour réunir les deux fiches");

        // Deux noms sans rapport peuvent se trouver ici par un tiers : ce ne sont pas des homonymes.
        string? Kin(int a, int b)
        {
            var pairs = groups.Members(a).SelectMany(x => groups.Members(b).Select(y => score.Explain(candidates[x], candidates[y]))).Where(clues => clues.Count > 0).ToArray();
            return pairs.Length == 0 ? null : pairs.Any(clues => clues.All(c => c.Text != Score.Part && c.Text != Score.Typo)) ? "même nom" : "nom proche";
        }
    }

    // Deux noms sans rien de commun ne se rejoignent que par un tiers qui porte les deux.
    private static double Pair(Candidate a, Candidate b, Score score) => score.Explain(a, b) is { Count: > 0 } clues ? clues.Sum(c => c.Weight) : 0;

    // Référence : le plus grand groupe relié par des liens certains, à défaut la mention la plus ancienne.
    // Toute autre mention porte le niveau de son score moyen avec le reste de la fiche.
    private static Member[] Level(IReadOnlyList<int> card, IReadOnlyList<Candidate> candidates, Groups groups, IReadOnlyList<int>[] certain, Score score)
    {
        var reference = card.Select(i => certain[i]).MaxBy(g => g.Count)!;
        if (reference.Count == 1)
            reference = [card.MinBy(i => (candidates[i].FirstYear ?? int.MaxValue, i))];
        return [.. card.Select(i =>
        {
            var reason = groups.Reason(i) is { } link ? new[] { link } : [];
            if (reference.Contains(i))
                return new Member(candidates[i].Id, true, null, reason);
            var others = card.Where(j => j != i).ToArray();
            var mean = others.Average(j => Pair(candidates[i], candidates[j], score));
            var closest = others.Select(j => score.Explain(candidates[i], candidates[j])).MaxBy(clues => clues.Sum(c => c.Weight))!;
            return new Member(candidates[i].Id, mean >= Established, mean, [.. reason, Score.Describe(closest)]);
        })];
    }
}
