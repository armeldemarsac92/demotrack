using System.Text.RegularExpressions;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class GoldenTests
{
    private static readonly string Text = File.ReadAllText(Path.Combine(SchemaTests.Root(), "tests", "golden", "paires-journal-officiel.md"));

    [Fact]
    public void TheFileHoldsAHundredPairsOfDifferentActs()
    {
        var pairs = Golden.Parse(Text);
        Assert.Equal(100, pairs.Length);
        Assert.Equal(200, pairs.SelectMany(p => new[] { p.First, p.Second }).Distinct().Count());
        Assert.All(pairs, p => Assert.NotEqual(p.First.Split(':')[0], p.Second.Split(':')[0]));
        // Deux cases cochées ne sont pas une réponse : la paire est à revoir.
        Assert.All(Text.Split("\n## Paire ").Skip(1), pair => Assert.InRange(Regex.Count(pair, @"^- \[[xX]\]", RegexOptions.Multiline), 0, 1));
        Assert.All(Text.Split("\n## Paire ").Skip(1), pair => Assert.Equal(2, Regex.Count(pair, "legifrance.gouv.fr/jorf/article_jo/JORFARTI")));
    }

    [Fact]
    public void NoDecisionOfTheProgramIsShown() =>
        Assert.DoesNotMatch("(?i)établi|probable|score|homonyme|person_id", Text.Split("\n## Paire ", 2)[1]);

    [Fact]
    public void TheMeasureStartsWithTheFirstAnswer()
    {
        static string Pair(string answer, string first, string second) => $"\n## Paire 1\n\n{string.Concat(new[] { "même personne", "deux personnes", "impossible à dire" }
            .Select(a => $"- [{(a == answer ? "x" : " ")}] {a}\n"))}\nRepères : `{first}` `{second}`\n";
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        var cards = new Dictionary<string, Guid> { ["a"] = one, ["b"] = one, ["c"] = two };
        Assert.Null(Golden.Measure(Golden.Parse(Pair("", "a", "b")), cards));

        var text = Pair("même personne", "a", "b") + Pair("deux personnes", "a", "b") + Pair("même personne", "a", "c") + Pair("impossible à dire", "a", "c")
            + Pair("même personne", "a", "inconnue") + Pair("", "a", "b");
        // Deux paires réunies, une à raison. Deux paires à réunir et connues, une réunie.
        Assert.Equal(new Golden(6, 5, 1, 1, 0.5, 0.5), Golden.Measure(Golden.Parse(text), cards));
    }
}
