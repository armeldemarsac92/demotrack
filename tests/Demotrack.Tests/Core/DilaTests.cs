using System.Text.Json;
using Demotrack.Core.Api;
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
        Assert.Equal([new("dila", service.Key), new("dila", "185945"), new("siren", "130009186"), new("siret", "13000918600011")], service.Identifiers);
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
    public void AnEditionInTheOldFormatGivesServicesAndTheirMinistry()
    {
        var rows = new Dila().Read(Extrait.Zip("dila-2019.rdf"), new("annuaire", "https://exemple.test", new(2019, 1, 2))).ToArray();
        Assert.Equal(["Aumôneries militaires:rubrique", "Direction de l'information légale et administrative (DILA):service", "Premier ministre:service", "Service des contrôles - RH, santé et affaires publiques:service"],
            rows.OfType<OrgMention>().Select(o => $"{o.Label}:{o.Kind}").Order(StringComparer.Ordinal));
        var link = Assert.Single(rows.OfType<Claim>());
        Assert.Equal(("ministère", "185945", "Premier ministre", "http://lannuaire.service-public.fr/185945"), (link.Kind, link.Org!.Key, link.OtherOrg!.Label, link.Locator));
        // La CNIL est citée comme ministère, sans service de ce nom exact.
        Assert.Equal("ministère de rattachement sans service correspondant", Assert.Single(rows.OfType<Rejection>()).Reason);
    }

    [Fact]
    public async Task AServiceThatDisappearedKeepsItsCardAndItsDates()
    {
        const string root = "https://echanges.dila.gouv.fr/OPENDATA/RefOrgaAdminEtat/";
        await using var fixture = await Fixture.CreateAsync();
        fixture.Web.Pages[root + "FluxHistorique/"] = """<a href="/OPENDATA/">..</a> <a href="2019/">2019/</a>""";
        fixture.Web.Pages[root + "FluxHistorique/2019/"] = Listing("20190109", "20190102");
        fixture.Web.Pages[root + "FluxAnneeCourante/"] = Listing("20261130", "20261201", "latest");
        fixture.Web.Files[root + "FluxHistorique/2019/" + Name("20190102")] = Bytes("dila-2019.rdf");
        foreach (var day in new[] { "20261130", "20261201" })
            fixture.Web.Files[root + "FluxAnneeCourante/" + Name(day)] = Bytes("dila.json");
        Assert.Equal((2, null), (await fixture.FetchAsync(true, new Dila())).Select(r => (r.New, r.Error)).Single());
        // Une édition par mois passé : celle du 9 janvier 2019 n'est pas demandée.
        Assert.DoesNotContain(fixture.Web.Requests, r => r.Contains("20190109", StringComparison.Ordinal));
        Assert.Null(Assert.Single(await fixture.ReadAsync(new Dila())).Error);
        await fixture.BuildAsync();

        var gone = await ShowAsync("Service des contrôles - RH, santé et affaires publiques");
        Assert.Equal((new(2019, 1, 2), new(2019, 1, 2), false, 1), Dates(gone));
        // Le nom d'aujourd'hui, l'ancien numéro reconnu, et un ministère qui n'est plus donné.
        var kept = await ShowAsync("Direction de l'information légale et administrative");
        // Une pièce pour la première date, une pour la dernière.
        Assert.Equal((new(2019, 1, 2), new(2026, 12, 1), true, 2), Dates(kept));
        Assert.Contains("Direction de l'information légale et administrative (DILA)", kept.Names);
        Assert.Equal(("Premier ministre", new DateOnly(2019, 1, 2)), kept.FormerParents.Select(p => (p.Name, p.SeenOn)).Single());
        Assert.Empty(kept.Parents);
        Assert.NotEmpty(kept.Children);

        static (DateOnly, DateOnly, bool, int) Dates(OrganizationShown shown) => (shown.Listed!.From, shown.Listed.To, shown.Listed.Current, shown.Listed.Proofs.Length);

        async Task<OrganizationShown> ShowAsync(string name)
        {
            await using var db = await fixture.Database.Source.OpenConnectionAsync();
            return (await OrganizationReads.ReadAsync(db, Assert.Single(await fixture.ReadAsync<Guid>($"SELECT id FROM live.org WHERE name = '{name.Replace("'", "''")}'")), 1, default))!;
        }

        static string Name(string day) => $"dila_refOrga_admin_Etat_fr_{day}.zip";
        static string Listing(params string[] days) => string.Join('\n', days.Select(d => $"""<a href="{Name(d)}">{Name(d)}</a>"""));
        static byte[] Bytes(string name)
        {
            using var copy = new MemoryStream();
            Extrait.Zip(name).CopyTo(copy);
            return copy.ToArray();
        }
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
