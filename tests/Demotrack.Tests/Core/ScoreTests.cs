using System.Text.Json;
using Demotrack.Core;
using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class ScoreTests
{
    internal sealed record Reference(int Noms, ReferenceGroup[] Groupes);
    internal sealed record ReferenceGroup(double Frequence, int?[][] Mentions, double[] Scores, int[] Fiches);

    // Produit par docs/prototype-rapprochement.mjs (45 000 personnes, graine 7) : 60 noms portés par plusieurs personnes.
    internal static readonly Reference Prototype = JsonSerializer.Deserialize<Reference>(Extrait.Bytes("prototype.json"), JsonSerializerOptions.Web)!;

    internal static Candidate[] Mentions(ReferenceGroup group, int name) => [.. group.Mentions.Select((m, i) => new Candidate(new Guid(name, (short)i, 0, new byte[8]))
    {
        Name = new("p", m[5] is { } second ? [$"{second}"] : [], [new($"n{name}", [])]),
        Corps = m[0]?.ToString(), Ministry = m[1]?.ToString(), Organizations = [$"{m[2]}"], Offices = [$"fonction numero {m[3]}"],
        PreviousOffice = m[4] is { } previous ? $"fonction numero {previous}" : null, FirstYear = m[6], LastYear = m[6]
    })];

    [Fact]
    public void TheScoreIsTheOneOfThePrototype()
    {
        var compared = 0;
        foreach (var (group, name) in Prototype.Groupes.Select((g, i) => (g, i)))
        {
            var mentions = Mentions(group, name);
            var score = new Score((_, _) => group.Frequence, Prototype.Noms);
            var actual = mentions.SelectMany((a, i) => mentions.Skip(i + 1).Select(b => score.Total(a, b))).ToArray();
            Assert.Equal(group.Scores.Length, actual.Length);
            for (var i = 0; i < actual.Length; i++)
                Assert.InRange(actual[i] - group.Scores[i], -1e-5, 1e-5);
            compared += actual.Length;
        }
        Assert.True(compared > 1000, $"{compared} paires");
    }

    [Fact]
    public void AScoreIsExplainedInOneReadableLine()
    {
        var first = new Candidate(Guid.NewGuid()) { Name = Names.Read("Fabienne", "BUCCIO"), Corps = "prefet", Civility = "Mme", Offices = ["prefet region nouvelle aquitaine"], LastYear = 2019, FirstYear = 2019 };
        var second = new Candidate(Guid.NewGuid()) { Name = Names.Read("Fabienne", "BUCCIO"), Corps = "prefet", Civility = "M.", PreviousOffice = "prefet hors classe prefet region nouvelle aquitaine", LastYear = 2022, FirstYear = 2022 };
        Assert.Equal("fonction précédente citée +6,0 ; civilités différentes −4,0 ; nom porté par 2 personnes sur un million +2,8 ; même corps +2,4",
            Score.Describe(new Score((_, _) => 2e-6, 29126).Explain(first, second)));
    }

    // Un ministre signe la composition de son cabinet : la pièce dit la fonction qu'il tient, sans être un fait de sa carrière.
    [Fact]
    public void AnOfficeHeldByTheSignerCountsLikeAFact()
    {
        Person Signer(string key, string office, string body) => new(Ids.From(key), "test", key, "Alix FICTIVE", "Alix", "FICTIVE", null, null, null, [],
            new Dictionary<string, string> { ["qualité"] = office, [Candidate.HeldOffice] = office, [Candidate.HeldAt] = body }, default, default);
        var minister = new Person(Ids.From("décret"), "test", "décret", "Alix FICTIVE", "Alix", "FICTIVE", null, null, null, [], new Dictionary<string, string>(), default, default);
        var ministry = new Organization(Ids.From("ministère"), "test", "ministère", "Ministère de la culture", null, [], new Dictionary<string, string>());
        var named = new Fact(Ids.From("fait"), "test", "fait", "fonction", minister.Id, ministry.Id, null, null, "ministre de la culture", null, null, null, null, null, null, new Dictionary<string, string>(), default, default);
        var people = Candidate.Prepare(new([minister, Signer("A", "ministre de la culture", "Ministère de la culture"), Signer("B", "ministre de la culture", "Ministère de la culture")], [ministry], [named]));
        var score = new Score((_, _) => 1.0 / 29126, 29126);
        Assert.All([(0, 1), (0, 2), (1, 2)], pair => Assert.True(score.Total(people[pair.Item1], people[pair.Item2]) > 2.2));
        // La fonction tenue n'est pas aussi une fonction précédente : elle ne compte qu'une fois.
        Assert.All(people, person => Assert.Null(person.PreviousOffice));
    }

    [Fact]
    public void AMissingValueWeighsNothing()
    {
        var (first, second) = (new Candidate(Guid.NewGuid()) { Name = Names.Read("Anne", "MARTIN"), Corps = "prefet", Civility = "Mme", Ministry = "INT" },
            new Candidate(Guid.NewGuid()) { Name = Names.Read("Anne", "MARTIN") });
        Assert.Single(new Score((_, _) => 1e-5, 1000).Explain(first, second));
        Assert.Empty(new Score((_, _) => 1e-5, 1000).Explain(first, new(Guid.NewGuid()) { Name = Names.Read("Paul", "MARTIN") }));
    }

    [Fact]
    public void AnOfficeIsTheSameInThePlural() =>
        Assert.Equal(Candidate.Office("Conseillère du commerce extérieur de la France"), Candidate.Office("conseillers du commerce extérieur de la France"));

    // Un mot rare relie deux actes. Un mot que tout le monde porte ne prouve rien.
    [Theory]
    [InlineData(0.0061, "medecin ophtalmologie", "syndicat ophtalmologie", "fonctions proches +2,1")]
    [InlineData(0.0061, "conseiller ophtalmologie", "conseiller ophtalmologie", "même fonction +2,1")]
    [InlineData(1e-6, "medecin ophtalmologie", "syndicat ophtalmologie", "fonctions proches +4,0")]
    [InlineData(0.2, "medecin ophtalmologie", "syndicat ophtalmologie", null)]
    [InlineData(1e-6, "medecin ophtalmologie", "sous prefet", null)]
    public void ASharedWordWeighsAccordingToItsRarity(double share, string first, string second, string? clue) => Assert.Equal(clue, Explain(share, first, second, []));

    // Un même organisme partage déjà son nom : le signe ne compte qu'une fois.
    [Theory]
    [InlineData(1e-6, "fonctions proches +1,0")]
    [InlineData(0.0061, null)]
    public void WordsOfTheSameOrganizationAreNotCountedTwice(double share, string? clue) => Assert.Equal(clue, Explain(share, "medecin ophtalmologie", "syndicat ophtalmologie", ["societe ophtalmologie"]));

    private static string? Explain(double share, string first, string second, string[] organizations)
    {
        Candidate Act(string office) => new(Guid.NewGuid()) { Name = Names.Read("Anne", "MARTIN"), Offices = [office], Words = office.Split(' '), Organizations = organizations };
        var clues = new Score((_, _) => 1e-5, 1000, null, new Dictionary<string, double> { ["ophtalmologie"] = share }).Explain(Act(first), Act(second));
        return clues.Where(c => c.Text is "même fonction" or "fonctions proches").Select(c => Score.Describe([c])).SingleOrDefault();
    }

    [Theory]
    [InlineData("administratrice de l'État", "administrateur de l’Etat")]
    [InlineData("conseillère des affaires étrangères", "Conseiller des affaires étrangères")]
    [InlineData("ingénieure générale des ponts, des eaux et des forêts", "ingénieur général des ponts, des eaux et des forêts")]
    [InlineData("professeure des universités", "professeur des universités")]
    [InlineData("présidente de section", "président de section")]
    [InlineData("cheffe de cabinet adjointe", "chef de cabinet adjoint")]
    [InlineData("préfète de la région Nouvelle-Aquitaine", "préfet de la région Nouvelle-Aquitaine")]
    [InlineData("directrice générale déléguée", "directeur général délégué")]
    public void TwoSpellingsOfOneOfficeAreEqual(string first, string second) => Assert.Equal(Candidate.Comparable(first), Candidate.Comparable(second));
}
