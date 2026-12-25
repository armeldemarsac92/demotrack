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
}
