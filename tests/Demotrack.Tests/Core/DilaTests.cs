using System.Text.Json;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class DilaTests
{
    private static readonly Row[] Rows = [.. new Dila().Read(Extrait.Zip("dila.json"), new("annuaire", "https://exemple.test", new(2026, 12, 24)))];

    [Fact]
    public void ServicesHierarchyAndPeopleAreRead()
    {
        var service = Rows.OfType<OrgMention>().Single(o => o.Label == "Direction de l'information légale et administrative");
        Assert.Equal([new("dila", service.Key), new("siren", "130009186"), new("siret", "13000918600011")], service.Identifiers);
        Assert.Contains(Rows.OfType<Claim>(), c => c.Kind == "rattachement" && c.OtherOrg == service && c.Org!.Label == "Sous-direction des publics et des produits");
        Assert.Equal("rubrique", Rows.OfType<OrgMention>().Single(o => o.Label.StartsWith("Comités", StringComparison.Ordinal)).Kind);

        var post = Rows.OfType<Claim>().First(c => c.Person is not null);
        Assert.Equal(("Directrice", "Mme", "ingénieure générale des ponts, des eaux et des forêts", "JORFTEXT000052184891"),
            (post.Title, post.Person!.Civility, post.Person.Attributes["grade"], post.Attributes["textes_cités"]));
        // La date de modification du service ne date pas la prise de poste.
        Assert.Null(post.Starts);
        Assert.Single(Rows.OfType<Rejection>(), r => r.Reason == "poste sans personne nommée");
    }

    [Fact]
    public void EveryPostOpensItsPlaceInTheSourceFile()
    {
        using var json = JsonDocument.Parse(Extrait.Bytes("dila.json"));
        foreach (var post in Rows.OfType<Claim>().Where(c => c.Person is not null))
        {
            var found = post.Locator.Split('/').Skip(1).Aggregate(json.RootElement,
                (element, step) => int.TryParse(step, out var index) ? element[index] : element.GetProperty(step));
            Assert.Equal(post.Title, found.GetProperty("fonction").GetString());
            Assert.Equal(post.Person!.FamilyName, found.GetProperty("personne").GetProperty("nom").GetString());
        }
    }
}
