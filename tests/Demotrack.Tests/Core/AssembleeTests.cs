using System.Text.Json;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class AssembleeTests
{
    private static Row[] Read(string file) => [.. new Assemblee().Read(Extrait.ZipFolder("assemblee"), new(file, "https://exemple.test", new(2026, 12, 24)))];
    private static readonly Row[] Rows = Read("AMO20");

    [Fact]
    public void TheChamberCarriesItsDirectoryNumber() =>
        Assert.Equal([Dila.Assembly], Rows.OfType<Claim>().First(c => c.Kind == "mandat" && c.Org!.Key == "assemblee-nationale").Org!.Identifiers);

    // « Les Républicains » est aussi un parti : sans le mot « Groupe », les fonctions dans le parti menaient à la fiche du groupe (#659).
    [Theory]
    [InlineData("Les Républicains", "Groupe Les Républicains")]
    [InlineData("Groupe Union Centriste", "Groupe Union Centriste")]
    [InlineData("Non inscrit", "Non inscrit")]
    [InlineData("Députés n'appartenant à aucun groupe", "Députés n'appartenant à aucun groupe")]
    public void AParliamentaryGroupSaysItIsOne(string label, string name) => Assert.Equal(name, Assemblee.GroupName(label));

    [Fact]
    public void OnlyAGroupIsRenamed()
    {
        Assert.Equal(("Les Républicains", "Groupe Les Républicains"), (Assemblee.Body("a", Assemblee.Group, "Les Républicains", "1").Excerpt, Assemblee.Body("a", Assemblee.Group, "Les Républicains", "1").Label));
        Assert.Equal("Commission des finances", Assemblee.Body("a", "COMPER", "Commission des finances", "1").Label);
    }

    [Fact]
    public void AMinisterCitesTheDecreeOfTheirAppointment()
    {
        Assert.Contains("Gouvernement_du_2024-09-06", Rows.OfType<PersonMention>().Single(p => p.Key == "PA368").Attributes["textes_cités"].Split(' '));
        Assert.False(Rows.OfType<PersonMention>().Single(p => p.Key == "PA841605").Attributes.ContainsKey("textes_cités"));
    }

    [Fact]
    public void ADeputyHasDatedMandatesAndNamedStaff()
    {
        var deputy = Rows.OfType<PersonMention>().Single(p => p.Key == "PA841605");
        Assert.Equal([new("assemblee", "PA841605"), new("hatvp:page", "golliot-antoine-27428")], deputy.Identifiers);
        Assert.Equal("https://www.assemblee-nationale.fr/dyn/deputes/PA841605", deputy.Attributes["page"]);
        // Une personne jamais députée n'a pas de page à l'Assemblée.
        Assert.All(Rows.OfType<Claim>().Where(c => c.Person is not null).GroupBy(c => c.Person!).Where(g => g.All(c => c.Title != "Député")), g => Assert.False(g.Key.Attributes.ContainsKey("page")));
        var mandate = Rows.OfType<Claim>().Single(c => c.Person == deputy && c.Kind == "mandat");
        Assert.Equal(("Député", "Assemblée nationale", new DateOnly(2024, 7, 7), "Pas-de-Calais, circonscription 5"),
            (mandate.Title, mandate.Org!.Label, mandate.Starts!.Value, mandate.Attributes["circonscription"]));

        var staff = Rows.OfType<Claim>().First(c => c.Kind == "collaboration parlementaire" && c.OtherPerson == deputy);
        Assert.NotEqual(deputy, staff.Person);
        Assert.Empty(staff.Person!.Identifiers);
        Assert.Null(staff.Starts);
        Assert.Contains(Rows.OfType<Claim>(), c => c.Kind == "fonction gouvernementale" && c.Org!.Kind == "ministère");
        // L'appartenance à un parti n'est pas reprise.
        Assert.Contains(Rows.OfType<Rejection>(), r => r.Reason.Contains("parti", StringComparison.Ordinal));
    }

    // Inscrit au 20 juin 2007, date de l'élection générale. Il ne siège qu'à partir du 30 juillet 2011.
    [Fact]
    public void ASubstituteStartsTheDayTheyTakeTheSeatAndTheReasonsAreQuoted()
    {
        var mandate = Rows.OfType<Claim>().Single(c => c.Person!.Key == "PA267460" && c.Kind == "mandat");
        Assert.Equal((new DateOnly(2011, 7, 30), new DateOnly(2012, 6, 16)), (mandate.Starts!.Value, mandate.Ends!.Value));
        Assert.Contains("remplacement d'un député nommé au Gouvernement", mandate.Excerpt);
        Assert.Contains("reprise de l'exercice du mandat d'un ancien membre du Gouvernement", mandate.Excerpt);
    }

    // Le fichier ne donne que le numéro du suppléant : son nom vient de sa propre fiche, quand il a siégé.
    [Fact]
    public void ASubstituteWhoSatIsNamedWithTheDeputyTheyWereElectedWith()
    {
        var claim = Assert.Single(Rows.OfType<Claim>(), c => c.Kind == "suppléance");
        Assert.Equal(("PA267460", "Suppléant", new DateOnly(2007, 6, 20), new DateOnly(2011, 7, 29)), (claim.Person!.Key, claim.Title, claim.Starts!.Value, claim.Ends!.Value));
        Assert.StartsWith("Raymond Lancelin (PA267460). Suppléant de Claude Greff, Assemblée nationale", claim.Excerpt);
        Assert.Contains(Rows.OfType<Rejection>(), r => r.Reason == "suppléant sans nom dans le fichier");
    }

    [Fact]
    public void ADeputyPresentInBothFilesIsTheSameRecord() =>
        Assert.Equal(Rows.Select(r => r.Id("assemblee")), Read("AMO30").Select(r => r.Id("assemblee")));

    [Fact]
    public void ABirthDateIsOnlyKeptForMatching()
    {
        Assert.Contains(Rows.OfType<PersonMention>(), p => p.Birth == "1900-01-01");
        Assert.All(Rows, r => Assert.DoesNotContain("1900", r.Excerpt + r.Locator + r.Key));
        Assert.All(Rows.OfType<PersonMention>(), p => Assert.DoesNotContain("1900", p.AttributesJson));
    }

    [Fact]
    public void EveryLocatorOpensItsPlaceInTheSourceFile()
    {
        foreach (var claim in Rows.OfType<Claim>())
        {
            var (file, pointer) = (claim.Locator.Split('#')[0], claim.Locator.Split('#')[1]);
            using var json = JsonDocument.Parse(Extrait.Bytes($"assemblee/{file}"));
            var found = pointer.Split('/').Skip(1).Aggregate(json.RootElement,
                (element, step) => int.TryParse(step, out var index) ? element[index] : element.GetProperty(step));
            Assert.Equal(JsonValueKind.Object, found.ValueKind);
        }
    }
}
