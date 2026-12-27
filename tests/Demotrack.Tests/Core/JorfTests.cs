using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class JorfTests
{
    private static readonly Row[] Rows =
        [.. new Jorf().Read(Extrait.TarFolder("jorf"), new("JORF_20261223-220122", "https://exemple.test", new(2026, 12, 23))).SelectMany(row => row is ToRead text ? text.Meanwhile : [row])];
    private static readonly Claim[] Claims = [.. Rows.OfType<Claim>()];

    [Fact]
    public void AnAppointmentKeepsTheQualityTheMinistryAndItsArticle()
    {
        var claim = Assert.Single(Claims, c => c.Person!.RawName == "Samuel VALCKE");
        Assert.Equal(("Samuel", "VALCKE", "M."), (claim.Person!.GivenNames, claim.Person.FamilyName, claim.Person.Civility));
        Assert.Equal("agent contractuel", claim.Person.Attributes["qualité"]);
        Assert.Equal(("TRAK2631224A", "TRA", "JORFTEXT000055319866"),
            (claim.Person.Attributes["nor"], claim.Person.Attributes["ministère"], claim.Person.Attributes["texte"]));
        Assert.StartsWith("sous-directeur des affaires juridiques", claim.Title, StringComparison.Ordinal);
        Assert.EndsWith("ministère des transports", claim.Title, StringComparison.Ordinal);
        Assert.Equal(new SourceDate("1er janvier 2027", new(2027, 1, 1), "day"), claim.Starts);
        Assert.Equal("https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000055319869", claim.Attributes["page"]);
        Assert.Contains("alinéa 1", claim.Locator, StringComparison.Ordinal);
        // Un numéro d'acte n'identifie pas une personne.
        Assert.All(Rows.OfType<PersonMention>(), p => Assert.Empty(p.Identifiers));
    }

    [Fact]
    public void AnAttestedEndIsAnEndNotAStart()
    {
        var claim = Assert.Single(Claims, c => c.Key.StartsWith("JORFARTI000055319694", StringComparison.Ordinal));
        Assert.Equal("fin de fonctions", claim.Attributes["mesure"]);
        Assert.Null(claim.Starts);
        Assert.NotNull(claim.Ends?.Value);
    }

    // L'Assemblée ne cite pas le décret, mais fait commencer la fonction à sa date (#713).
    [Fact]
    public void ADecreeFormingTheGovernmentIsAlsoKnownByItsDates()
    {
        Assert.Equal("Gouvernement_du_2026-02-26 Gouvernement_du_2026-02-27", Assert.Single(Claims, c => c.Person!.RawName == "Catherine PÉGARD").Person!.Attributes["textes_cités"]);
        Assert.False(Assert.Single(Claims, c => c.Person!.RawName == "Mohamed AMOURA").Person!.Attributes.ContainsKey("textes_cités"));
    }

    [Fact]
    public void AReplacedPersonIsNotTheAppointee()
    {
        var claim = Assert.Single(Claims, c => c.Person!.RawName == "Jean-Baptiste MARIE");
        Assert.DoesNotContain("remplacement", claim.Title, StringComparison.Ordinal);
        Assert.Null(claim.Starts);
    }

    [Fact]
    public void ACollectiveListNamesEachMember()
    {
        Assert.Equal([("Charlotte PARMENTIER-LECOCQ", "fin de fonctions"), ("Rachida DATI", "fin de fonctions")], Of("JORFARTI000053586373"));
        Assert.Equal([("Catherine PÉGARD", "nomination")], Of("JORFARTI000053586374"));
        Assert.Equal([("Maud BREGEON", "nomination")], Of("JORFARTI000053586375"));
        Assert.Equal([("Mohamed AMOURA", "nomination"), ("Stéphane GRANSEIGNE", "nomination")], Of("JORFARTI000054070287"));
        var adviser = Assert.Single(Claims, c => c.Person!.RawName == "Mohamed AMOURA");
        Assert.StartsWith("conseiller en charge de l'égalité des chances au cabinet de la ministre déléguée", adviser.Title, StringComparison.Ordinal);
        Assert.Equal(new(2026, 5, 4), adviser.Starts!.Value);

        static (string, string)[] Of(string article) => [.. Claims.Where(c => c.Key.StartsWith(article, StringComparison.Ordinal))
            .Select(c => (c.Person!.RawName, c.Attributes["mesure"])).Order()];
    }

    [Theory]
    [InlineData("Frédéric de CARMOY", "Frédéric", "de CARMOY")]
    [InlineData("Marguerite COSTA de BEAUREGARD", "Marguerite", "COSTA de BEAUREGARD")]
    [InlineData("Jean Delpech de Saint-Guilhem", "Jean", "Delpech de Saint-Guilhem")]
    public void AParticleBelongsToTheFamilyName(string name, string given, string family) =>
        Assert.Equal((given, family), Jorf.Split(name));

    [Fact]
    public async Task OnlyEditionsPublishedAfterTheLatestStockAreListed()
    {
        var web = new FakeWeb();
        web.Pages["https://echanges.dila.gouv.fr/OPENDATA/JORF/"] = """
            <a href="Freemium_jorf_global_20250713-140000.tar.gz">x</a> <a href="Freemium_jorf_global_20261108-140000.tar.gz">x</a>
            <a href="JORF_20261107-220122.tar.gz">x</a> <a href="JORF_20261109-220122.tar.gz">x</a>
            """;
        using var client = new HttpClient(web);
        Assert.Equal([new RemoteFile("Freemium_jorf_global_20261108-140000", "https://echanges.dila.gouv.fr/OPENDATA/JORF/Freemium_jorf_global_20261108-140000.tar.gz", new(2026, 11, 8), true),
            new RemoteFile("JORF_20261109-220122", "https://echanges.dila.gouv.fr/OPENDATA/JORF/JORF_20261109-220122.tar.gz", new(2026, 11, 9), true)],
            await new Jorf().ListAsync(client, default));
    }
}
