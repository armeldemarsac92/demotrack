using System.Xml.Linq;
using System.Xml.XPath;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class HatvpTests
{
    private static readonly Row[] Rows = [.. new Hatvp().Read(new MemoryStream(Extrait.Bytes("hatvp.xml")), new("declarations.xml", "https://exemple.test", new(2026, 12, 24)))];

    [Fact]
    public void ADeclarationGivesItsPersonMandateAndActivities()
    {
        Assert.Equal(2, Rows.OfType<PersonMention>().Count());
        var mandate = Rows.OfType<Claim>().First(c => c.Kind == "mandat");
        Assert.Equal(("Député", "Assemblée nationale"), (mandate.Title, mandate.Org!.Label));
        Assert.Equal("day", mandate.Starts!.Precision);

        var work = Rows.OfType<Claim>().First(c => c.Kind == "activité professionnelle");
        Assert.Equal(("Avocat Associé Droit Sociétés", "ACG Société Avocats"), (work.Title, work.Org!.Label));
        Assert.Equal(new("01/2019", new(2019, 1, 1), "month"), work.Starts);
        Assert.Equal(new("07/2022", new(2022, 7, 1), "month"), work.Ends);
        // Le secteur est classé plus tard : rien n'est supposé ici.
        Assert.All(Rows.OfType<OrgMention>(), o => Assert.Null(o.Kind));
        Assert.Contains(Rows.OfType<OrgMention>(), o => o.Identifiers is [{ Authority: "insee:DEP" }]);
    }

    [Fact]
    public void AMunicipalMandateNamesItsTown()
    {
        var mandate = Rows.OfType<Claim>().First(c => c.Title == "conseillère municipale déléguée de Saintes");
        Assert.Equal("Commune de Saintes", mandate.Org!.Label);
        Assert.Equal(mandate.Title, mandate.Org.Excerpt);
    }

    [Theory]
    [InlineData("Maire de Bois d'Arcy", "de Bois d'Arcy")]
    [InlineData("1ère Adjointe au Maire de la commune de Saint-Simon (46320)", "de Saint-Simon")]
    [InlineData("Adjoint au Maire d'Aix-en-Provence", "d'Aix-en-Provence")]
    [InlineData("maire des Lilas", "des Lilas")]
    [InlineData("Conseiller municipal d'opposition", null)]
    [InlineData("Conseillère municipale déléguée à la petite enfance", null)]
    [InlineData("Maire d'une commune", null)]
    [InlineData("Maire", null)]
    public void OnlyANamedTownIsRead(string mandate, string? town) => Assert.Equal(town, Hatvp.TownOf(mandate));

    [Fact]
    public void PrivateSectionsNeverLeaveTheReader()
    {
        // Dans l'extrait, conjoint, montants, commentaires et coordonnées ont été remplacés par ce repère.
        Assert.Contains("RUBRIQUE PRIVEE", System.Text.Encoding.UTF8.GetString(Extrait.Bytes("hatvp.xml")));
        foreach (var row in Rows)
            Assert.DoesNotContain("RUBRIQUE PRIVEE", string.Join('|', row.Content("hatvp")) + row.Excerpt);
        // La date de naissance sert au calcul : elle n'est ni dans l'extrait, ni dans un attribut.
        Assert.All(Rows.OfType<PersonMention>(), p => Assert.Equal("01/01/1900", p.Birth));
        Assert.All(Rows, r => Assert.DoesNotContain("1900", r.Excerpt));
    }

    [Fact]
    public void EveryRejectionIsExplained()
    {
        Assert.Contains(Rows.OfType<Rejection>(), r => r.Reason == "déclaration de patrimoine, hors périmètre");
        Assert.Contains(Rows.OfType<Rejection>(), r => r.Reason == "nom d'organisme non publié par la HATVP");
    }

    [Fact]
    public void EveryLocatorOpensItsPlaceInTheSourceFile()
    {
        var xml = XDocument.Load(new MemoryStream(Extrait.Bytes("hatvp.xml")));
        Assert.All(Rows, row => Assert.Single(xml.XPathSelectElements(row.Locator)));
    }

    [Fact]
    public async Task AParliamentMemberIsLinkedByTheOfficialPageAndNumbersNotByName()
    {
        var web = new FakeWeb();
        web.Pages["https://www.hatvp.fr/livraison/opendata/liste.csv"] = System.Text.Encoding.UTF8.GetString(Extrait.Bytes("hatvp-liste.csv"));
        using var client = new HttpClient(web);
        var files = await new Hatvp().ListAsync(client, default);
        // Toutes les fonctions, mais jamais une déclaration de patrimoine.
        Assert.All(files.Skip(2), f => Assert.Matches("-dia?m?[0-9]+-", f.Url));
        Assert.Contains(files, f => f.ExternalId.StartsWith("sadi-abdel-madjid-8238/", StringComparison.Ordinal));
        var link = files.First(f => f.ExternalId.StartsWith("lahmar-abdelkader-27452/", StringComparison.Ordinal));

        var index = new Hatvp().Read(new MemoryStream(Extrait.Bytes("hatvp-liste.csv")), new("liste.csv", "", new(2026, 12, 25))).Cast<PersonMention>().ToArray();
        Assert.Contains(index, p => p.Identifiers.SequenceEqual([new("hatvp:page", "lahmar-abdelkader-27452"), new("assemblee", "PA841729")]));
        Assert.Contains(index, p => p.Identifiers[1].Authority == "senat");
        // L'index ne rattache à une autre source que les parlementaires.
        Assert.DoesNotContain(index, p => p.Identifiers[0].Value == "sadi-abdel-madjid-8238");

        // Le fichier individuel porte le même numéro que la déclaration du fichier complet.
        var declaration = XDocument.Load(new MemoryStream(Extrait.Bytes("hatvp.xml"))).Descendants("declaration").First(d => d.Element("uuid")!.Value == Rows.OfType<PersonMention>().First().Key);
        var linked = Assert.IsType<PersonMention>(Assert.Single(new Hatvp().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(declaration.ToString())),
            new(link.ExternalId, link.Url, new(2026, 12, 25)))));
        Assert.Equal(Rows.OfType<PersonMention>().First().Key, linked.Key);
        Assert.Equal([new("hatvp:page", "lahmar-abdelkader-27452")], linked.Identifiers);
        Assert.Equal("https://www.hatvp.fr/pages_nominatives/lahmar-abdelkader-27452", linked.Attributes["page"]);
    }

    [Fact]
    public void ABirthDateTypedAsTheStartOfAMandateIsNeverPublished()
    {
        var text = System.Text.Encoding.UTF8.GetString(Extrait.Bytes("hatvp.xml"));
        var birth = System.Text.RegularExpressions.Regex.Match(text, "<dateNaissance>(.*?)</dateNaissance>").Groups[1].Value;
        text = System.Text.RegularExpressions.Regex.Replace(text, "<dateDebutMandat>.*?</dateDebutMandat>", $"<dateDebutMandat>{birth}</dateDebutMandat>");
        var claims = new Hatvp().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), new("declarations.xml", "", new(2026, 12, 24))).OfType<Claim>().ToArray();
        Assert.Contains(claims, c => c is { Kind: "mandat", Starts: null } && c.Person!.Birth == birth);
        Assert.All(claims.Where(c => c.Person!.Birth == birth), c => Assert.DoesNotContain(birth, c.Excerpt, StringComparison.Ordinal));
    }

    // L'extrait porte la date de naissance 01/01/1900.
    [Theory]
    [InlineData("07/07/0202", true)]
    [InlineData("31/12/1913", true)]
    [InlineData("01/01/1914", false)]
    public void AStartBeforeFourteenIsUnknownAndStaysQuoted(string typed, bool unknown)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(System.Text.Encoding.UTF8.GetString(Extrait.Bytes("hatvp.xml")),
            "<dateDebutMandat>.*?</dateDebutMandat>", $"<dateDebutMandat>{typed}</dateDebutMandat>");
        var mandate = new Hatvp().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), new("declarations.xml", "", new(2026, 12, 24))).OfType<Claim>().First(c => c.Kind == "mandat");
        Assert.Equal((typed, unknown), (mandate.Starts!.Raw, mandate.Starts.Value is null));
        Assert.Contains(typed, mandate.Excerpt, StringComparison.Ordinal);
    }
}
