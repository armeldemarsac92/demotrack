using Demotrack.Core.Sources;

namespace Demotrack.Core.Build;

// Une réunion à tort : deux élus nés à des dates différentes sur une même fiche. La naissance n'y figure pas.
internal sealed record Mistake(string Name, string? FirstPlace, string? SecondPlace, double Score, string Reason);

// La qualité du rapprochement sur une population dont on connaît la réponse.
// Precision : part des paires réunies qui le sont à raison. Recall : part des paires d'une même personne qui sont réunies.
internal sealed record Precision(double Value, double Recall, long JoinedPairs, IReadOnlyList<Mistake> Worst)
{
    private const int Listed = 50;

    // Rapproche les élus du répertoire sans leur date de naissance, puis compare avec elle.
    // Même nom et même date : une personne. Dates différentes : deux personnes.
    internal static Precision? Measure(IReadOnlyList<Elected> population, Rarity rarity, Weights? weights = null)
    {
        var candidates = population.Select((elected, i) => new Candidate(new Guid(i, 0, 0, new byte[8]))
        {
            Name = Names.Read(elected.Given, elected.Family), Civility = elected.Civility, Organizations = elected.Places
        }).Where(c => c.Name is not null).ToDictionary(c => c.Id);
        var matching = Matcher.Run([.. candidates.Values], rarity.Of, new([], []), weights);

        long joined = 0, right = 0;
        var mistakes = new List<(Mistake Mistake, Guid First, Guid Second)>();
        var score = new Score(rarity.Of, matching.Names, weights);
        foreach (var card in matching.Cards.Where(c => c.Length > 1))
            for (var i = 0; i < card.Length; i++)
                for (var j = i + 1; j < card.Length; j++)
                {
                    joined++;
                    var (first, second) = (Of(card[i].Mention), Of(card[j].Mention));
                    if (first.Birth == second.Birth)
                    {
                        right++;
                        continue;
                    }
                    var clues = score.Explain(candidates[card[i].Mention], candidates[card[j].Mention]);
                    mistakes.Add((new($"{first.Given} {first.Family}", first.Places.FirstOrDefault(), second.Places.FirstOrDefault(),
                        Math.Round(clues.Sum(c => c.Weight), 2), Score.Describe(clues)), card[i].Mention, card[j].Mention));
                }
        var expected = candidates.Values.GroupBy(c => (c.Name!.First, c.Name.Families[0].Key, Of(c.Id).Birth)).Sum(g => (long)g.Count() * (g.Count() - 1) / 2);
        return joined == 0 || expected == 0 ? null : new((double)right / joined, (double)right / expected, joined,
            [.. mistakes.OrderByDescending(m => m.Mistake.Score).ThenBy(m => m.First).ThenBy(m => m.Second).Take(Listed).Select(m => m.Mistake)]);

        Elected Of(Guid id) => population[BitConverter.ToInt32(id.ToByteArray())];
    }
}
