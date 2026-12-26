using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Demotrack.Core.Collect;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class SenatTableauxTests
{
    private static readonly Claim[] Mandates = [.. Read("ODSEN_ELUSEN").OfType<Claim>()];

    [Fact]
    public void ASenatorKeepsTheOfficialNumberAndEveryMandate()
    {
        var mandates = Mandates.Where(c => c.Person!.RawName == "Bruno Retailleau").ToArray();
        Assert.All(mandates, c => Assert.Equal("senat 04033B, Sénateur, Sénat", $"{c.Person!.Identifiers.Single().Authority} {c.Person.Identifiers.Single().Value}, {c.Title}, {c.Org!.Label}"));
        Assert.Contains(mandates, c => c.Starts!.Value == new DateOnly(2004, 10, 1));
        Assert.Contains("(de droit (membre du gouvernement))", Assert.Single(Mandates, c => c.Person!.RawName == "Philippe Tabarot").Excerpt, StringComparison.OrdinalIgnoreCase);
    }

    // La ligne d'une fonction répète l'appartenance, qui ne compte qu'une fois. Une commission mixte n'a pas de nom ici.
    [Fact]
    public void AMembershipIsReadOnceAndAFunctionApart()
    {
        var rows = Read("ODSEN_COMS");
        var claims = rows.OfType<Claim>().ToArray();
        Assert.Equal(claims.Length, claims.Select(c => c.Key).Distinct().Count());
        Assert.Contains(claims, c => c.Title == "Membre" && c.Org!.Label.StartsWith("commission de", StringComparison.Ordinal));
        Assert.Contains(claims, c => c.Title != "Membre");
        Assert.DoesNotContain(claims, c => c.Org!.Attributes["type"] == "Commission mixte paritaire" || c.Org.Label == "Aucune");
        Assert.Contains(rows, r => r is Rejection { Reason: "commission sans nom" });
    }

    [Fact]
    public void AGroupMembershipKeepsItsDatesAndTheGroupItsCode()
    {
        var rows = Read("ODSEN_HISTOGROUPES");
        var groups = rows.OfType<Claim>().Where(c => c.Person!.RawName == "Bruno Retailleau").ToArray();
        Assert.Contains(groups, c => c.Title == "Membre" && c.Org!.Identifiers.Single() == new Identifier("senat:groupe", "UMP") && c.Starts?.Value is not null);
        Assert.Contains(groups, c => c.Title == "Président");
        // Yvon Collin : une appartenance sans date de début, mais « Membre » depuis le 4 octobre 2011.
        Assert.Equal([null, "2008-10-02", "2011-10-04"], rows.OfType<Claim>().Where(c => c.Person!.FamilyName == "Collin").Select(c => c.Starts?.Raw[..10]).Order());
        Assert.Equal(rows.OfType<Claim>().Count(), rows.OfType<Claim>().Select(c => c.Key).Distinct().Count());
        Assert.All(rows.OfType<OrgMention>(), o => Assert.Equal((Assemblee.Group, Assemblee.GroupName(o.Label)), (o.Attributes["type"], o.Label)));
    }

    [Theory]
    [InlineData("commission des finances", true)]
    [InlineData("CE Tiktok", true)]
    [InlineData("Commission spéciale", false)]
    [InlineData("RURA", false)]
    [InlineData("Aucune", false)]
    public void ACodeOrACommonNameIsNoCommittee(string brief, bool named) => Assert.Equal(named, SenatTableaux.Names(brief));

    [Fact]
    public void AnEmptyOrTruncatedTableIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => new SenatTableaux().Read(new MemoryStream("% Requête\n"u8.ToArray()), On("ODSEN_GENERAL")).Count());
        Assert.Throws<InvalidDataException>(() => new SenatTableaux().Read(new MemoryStream("Matricule,Nom usuel\n1"u8.ToArray()), On("ODSEN_GENERAL")).Count());
    }

    private static Edition On(string name) => new(name, "", new(2026, 12, 26));
    private static Row[] Read(string name) => [.. new SenatTableaux().Read(new MemoryStream(Extrait.Bytes($"{name}.csv")), On(name))];
}
