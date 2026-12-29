using Demotrack.Core.Build;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class MatcherTests
{
    private static readonly Overrides None = new([], []);

    // Le prototype tient compte de 44 019 noms, le jeu d'essai de 60 : la fréquence est ramenée à la même échelle.
    private static readonly Candidate[] Mentions = [.. ScoreTests.Prototype.Groupes.SelectMany(ScoreTests.Mentions)];
    private static double Frequency(string first, string family) =>
        ScoreTests.Prototype.Groupes[int.Parse(family[1..])].Frequence * ScoreTests.Prototype.Noms / ScoreTests.Prototype.Groupes.Length;

    // Les fiches, indépendamment de leur ordre.
    private static string[] Cards(Matching matching) => [.. matching.Cards.Select(card => string.Join(' ', card.Select(m => m.Mention).Order())).Order(StringComparer.Ordinal)];

    [Fact]
    public void TheCardsAreThoseOfThePrototype()
    {
        var expected = ScoreTests.Prototype.Groupes.SelectMany((group, name) => ScoreTests.Mentions(group, name).Zip(group.Fiches).GroupBy(m => m.Second)
            .Select(card => string.Join(' ', card.Select(m => m.First.Id).Order()))).Order(StringComparer.Ordinal);
        Assert.Equal(expected, Cards(Matcher.Run(Mentions, Frequency, None)));
    }

    [Fact]
    public void TheOrderOfTheMentionsDoesNotMatter()
    {
        var expected = Matcher.Run(Mentions, Frequency, None);
        for (var seed = 0; seed < 5; seed++)
        {
            var shuffled = Mentions.ToArray();
            new Random(seed).Shuffle(shuffled);
            var actual = Matcher.Run(shuffled, Frequency, None);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));
        }
    }

    private static Candidate Mention(int id, string given = "Anne", string family = "MARTIN", int? year = null, string? birth = null, string? organization = null, string? identifier = null) =>
        new(new Guid(id, 0, 0, new byte[8]))
        {
            Name = Names.Read(given, family), FirstYear = year, LastYear = year, Birth = birth is null ? null : DateOnly.Parse(birth),
            Organizations = organization is null ? [] : [organization], Identifiers = identifier is null ? [] : [new("matricule", identifier)]
        };

    // Sans autre indice, le nom seul laisserait chaque mention sur sa fiche.
    [Fact]
    public void TheSameOfficeStartedOnTheSameDayJoinsTwoPieces()
    {
        const string Office = "directeur general finances publiques 2024-03-04";
        var (announced, signed) = (Starting(1, "annonce", Office), Starting(2, "décret", Office));
        var card = Assert.Single(Run(-1, announced, signed).Cards);
        Assert.All(card, m => Assert.Equal(["même fonction, commencée le même jour"], m.Reasons));
        // Un autre jour, une autre fonction ou la même pièce ne prouvent rien.
        Assert.Equal(2, Run(-1, announced, Starting(2, "décret", "directeur general finances publiques 2024-03-05")).Cards.Length);
        Assert.Equal(2, Run(-1, announced, Starting(2, "décret", "directeur general douanes 2024-03-04")).Cards.Length);
        Assert.Equal(2, Run(-1, announced, Starting(2, "annonce", Office)).Cards.Length);
        // Une naissance différente interdit toujours la fusion.
        Assert.Equal(2, Run(-1, announced with { Birth = new(1960, 1, 1) }, signed with { Birth = new(1970, 1, 1) }).Cards.Length);
        // La pièce cite deux personnes de ce nom : rien ne dit laquelle est l'autre.
        Assert.Equal(3, Run(-1, announced, signed, Starting(3, "décret", Office)).Cards.Length);
    }

    private static Candidate Starting(int id, string piece, string office) => Mention(id) with { Starts = [new(office, piece)] };

    // Le nom de la fonction compte au moins trois mots, et son jour est connu.
    [Theory]
    [InlineData("Directrice générale des finances publiques", "day", 1)]
    [InlineData("Directrice générale", "day", 0)]
    [InlineData("Directrice générale des finances publiques", "month", 0)]
    public void OnlyAPreciseOfficeWithItsDayIsKept(string title, string precision, int expected)
    {
        var none = new Dictionary<string, string>();
        var (person, day) = (Guid.NewGuid(), new DateOnly(2024, 3, 4));
        var inputs = new Inputs([new(person, "source", "clé", "Anne MARTIN", "Anne", "MARTIN", null, null, null, [], none, day, day)], [],
            [new(Guid.NewGuid(), "source", "clé", "nomination", person, null, null, null, title, null, day, precision, null, null, null, none, day, day)]);
        Assert.Equal(expected, Assert.Single(Candidate.Prepare(inputs)).Starts.Count);
    }

    // Un seul nom dans la base : le score du nom vaut -ln(1,03 × fréquence).
    private static Matching Run(double nameScore, params Candidate[] mentions) => Matcher.Run(mentions, (_, _) => Math.Exp(-nameScore) / 1.03, None);

    [Theory]
    [InlineData(5.0, 1, true, 0)]   // 0,993 : réunies, établi
    [InlineData(3.0, 1, false, 0)]  // 0,953 : réunies, probable
    [InlineData(1.0, 2, true, 1)]   // 0,731 : deux fiches et un renvoi
    [InlineData(-1.0, 2, true, 0)]  // 0,269 : deux fiches
    public void TheScoreDecidesOfTheCardAndItsLevel(double score, int cards, bool established, int homonyms)
    {
        var matching = Run(score, Mention(1, year: 2010), Mention(2, year: 2000));
        Assert.Equal((cards, homonyms), (matching.Cards.Length, matching.Homonyms.Length));
        Assert.Equal(established, matching.Cards.All(Matching.IsEstablished));
        if (cards == 1)
        {
            // La mention la plus ancienne sert de référence, l'autre porte le score et ses raisons.
            Assert.Null(matching.Cards[0].Single(m => m.Mention == new Guid(2, 0, 0, new byte[8])).Score);
            var other = matching.Cards[0].Single(m => m.Score is not null);
            Assert.Equal(score, other.Score!.Value, 6);
            Assert.StartsWith("nom porté par", Assert.Single(other.Reasons), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ACertainLinkIsTheReferenceEvenWhenTheNameIsCommon()
    {
        var matching = Run(-3, Mention(1, identifier: "7"), Mention(2, identifier: "7"), Mention(3, organization: "a"));
        Assert.Equal(2, matching.Cards.Length);
        Assert.All(matching.Cards.SelectMany(c => c), m => Assert.True(m.Established));
    }

    [Fact]
    public void AForbiddenPairIsNeverJoinedThroughAThirdMention()
    {
        var matching = Run(8, Mention(1, birth: "1950-01-01"), Mention(2), Mention(3, birth: "1980-01-01"));
        Assert.Equal(2, matching.Cards.Length);
        Assert.Empty(matching.Homonyms);
        Assert.DoesNotContain(matching.Cards, card => card.Length == 3);
    }

    [Fact]
    public void ABirthNameAndAUsageNameLeadToTheSameCard() =>
        Assert.Single(Run(5, Mention(1, "Françoise", "OBRY"), Mention(2, "Françoise", "RAGUENEAU née OBRY")).Cards);

    // Un nom proche doit apporter plus de preuves qu'un nom égal.
    [Theory]
    [InlineData("MARTIN", "MARTIN-DURAND", 5.0, 1)]
    [InlineData("MARTIN", "MARTIN-DURAND", 3.0, 2)]
    [InlineData("LEFEBVRE", "LEFEBVRES", 11.0, 1)]
    [InlineData("LEFEBVRE", "LEFEVRE", 5.0, 2)]
    [InlineData("MARTIN", "BERNARD", 9.0, 2)]
    [InlineData("LE GOFF", "LE ROUX", 9.0, 2)]
    [InlineData("DE SAINT FICTIF", "DE SAINT EXEMPLE", 9.0, 2)]
    public void ACloseNameIsComparedAndCostsMore(string first, string second, double score, int cards) =>
        Assert.Equal(cards, Run(score, Mention(1, family: first), Mention(2, family: second)).Cards.Length);

    [Fact]
    public void ACloseNameLeavesAReferenceWhenItIsNotEnough()
    {
        var homonym = Assert.Single(Run(3, Mention(1, family: "MARTIN"), Mention(2, family: "MARTIN-DURAND")).Homonyms);
        Assert.StartsWith("nom proche", homonym.Reason, StringComparison.Ordinal);
    }

    // « Laurent » est courant : le partager ne rapproche pas deux noms composés rares.
    [Fact]
    public void ACommonSharedPartProvesLittle() =>
        Assert.Equal(2, Matcher.Run([Mention(1, family: "BOULAY LAURENT"), Mention(2, family: "LAURENT-ATTHALIN")], (_, family) => family == "laurent" ? 0.1 : 1e-6, None).Cards.Length);
}
