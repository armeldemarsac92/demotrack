using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AmendementsArchivesTests
{
    private static readonly Row[] Rows = [.. new AmendementsArchives().Read(new MemoryStream(Extrait.Bytes("amendements-archives.csv")), new("14", "https://exemple.test", new(2026, 12, 28)))];
    private static Activity Amendment(string number) => Rows.OfType<Activity>().Single(a => a.Title == $"Amendement n° {number}");
    private static Participation[] Signers(string number) => [.. Rows.OfType<Participation>().Where(p => p.Activity.Key == Amendment(number).Key)];

    [Fact]
    public void AnAmendmentNamesItsAuthorItsBillAndItsOutcome()
    {
        var amendment = Amendment("CD48");
        Assert.Equal(("Adopté", new DateOnly(2017, 9, 22), "PRJLANR5L15B0155"), (amendment.Status, amendment.Starts?.Value, amendment.Details[AmendementsAssemblee.BillKey]));
        var author = Assert.Single(Signers("CD48"));
        Assert.Equal((AmendementsAssemblee.Author, new Identifier("assemblee", "PA720892")), (author.Role, Assert.Single(author.Person!.Identifiers)));
    }

    // Les cosignataires n'ont qu'un nom de famille : ils ne sont pas devinés.
    [Fact]
    public void OnlyTheAuthorIsLinked() => Assert.Single(Signers("10"));

    [Fact]
    public void AnAmendmentOfTheGovernmentIsNobodys() => Assert.Empty(Signers("AC93"));

    // Adresses vérifiées sur le site de l'Assemblée le 28 décembre 2026.
    [Theory]
    [InlineData("AC93", "https://www.assemblee-nationale.fr/14/amendements/1114/CION-CEDU/AC93.asp")]
    [InlineData("CD48", "https://www.assemblee-nationale.fr/dyn/15/amendements/0155/CION-DVP/CD48")]
    [InlineData("II-CF2509", "https://www.assemblee-nationale.fr/dyn/16/amendements/1680C/CION_FIN/CF2509")]
    // L'adresse d'une commission spéciale de la XIVe législature n'est pas connue.
    [InlineData("10", null)]
    public void TheOfficialPageIsGivenWhenItIsKnown(string number, string? page) => Assert.Equal(page, Amendment(number).Details.GetValueOrDefault("page"));
}
