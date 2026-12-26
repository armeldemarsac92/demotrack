using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extrait réel du jeu d'exemple : Nathalie Loiseau.
public sealed class ParlementEuropeenTests
{
    private static readonly string Folder = Path.Combine(SchemaTests.Root(), "backend", "Exemple", "data.europarl.europa.eu", "api", "v2");
    private static readonly Row[] People = Read("deputes-1", File.ReadAllText(Path.Combine(Folder, "meps", "197494")));

    [Fact]
    public void AMandateIsReadOnceAndHeldAtTheParliament()
    {
        var mandates = People.OfType<Claim>().Where(c => c.Kind == "mandat").ToArray();
        Assert.Equal(["2019-07-02 2024-07-15", "2024-07-16 "], mandates.Select(c => $"{c.Starts!.Raw} {c.Ends?.Raw}").Order());
        Assert.All(mandates, c => Assert.Equal(("Député européen", Dila.EuropeanParliament, new Identifier("europarl", "197494")), (c.Title, c.Org!.Identifiers.Single(), c.Person!.Identifiers.Single())));
        Assert.DoesNotContain(People.OfType<Claim>(), c => c.Title == "Membre" && c.Org!.Label == "Parlement européen");
        Assert.Contains(People.OfType<Claim>(), c => c.Title == "Vice-président" && c.Starts!.Raw == "2024-10-03");
        Assert.Equal(People.OfType<Claim>().Count(), People.OfType<Claim>().Select(c => c.Key).Distinct().Count());
    }

    [Theory]
    [InlineData("NATIONAL_POLITICAL_GROUP")]
    [InlineData("INTERGROUPS")]
    [InlineData("WORKING_GROUP")]
    public void APartyOrAnIntergroupIsNotRead(string sort)
    {
        var rows = Read("deputes-1", $$"""
            {"data":[{"identifier":"1","givenName":"Anne","familyName":"Exemple","hasMembership":[
              {"identifier":"1-f-1","memberDuring":{"startDate":"2024-07-16"},"organization":"org/9","role":"def/ep-roles/MEMBER","membershipClassification":"def/ep-entities/{{sort}}"}]}]}
            """);
        Assert.Empty(rows.OfType<Claim>());
        Assert.Single(rows.OfType<OrgMention>());
        Assert.Equal("parti national ou intergroupe, non lu", Assert.Single(rows.OfType<Rejection>()).Reason);
    }

    // « C02 » a désigné l'agriculture, puis les affaires juridiques. Un organe permanent garde son numéro quand il change de nom.
    [Fact]
    public void AReusedCodeSeparatesAndALastingBodyJoinsUnderItsLatestName()
    {
        var bodies = Read("organes-1", """
            {"data":[
              {"identifier":"1","label":"C02","prefLabel":{"fr":"Commission de l'agriculture"},"classification":"def/ep-entities/COMMITTEE_PARLIAMENTARY_STANDING","temporal":{"startDate":"1979-07-17"}},
              {"identifier":"2","label":"C02","prefLabel":{"fr":"Commission juridique"},"classification":"def/ep-entities/COMMITTEE_PARLIAMENTARY_STANDING","temporal":{"startDate":"1984-07-24"}},
              {"identifier":"3","label":"REGI","isVersionOf":"org/REGI","prefLabel":{"fr":"Commission de la politique régionale"},"classification":"def/ep-entities/COMMITTEE_PARLIAMENTARY_STANDING","temporal":{"startDate":"1999-07-21"}},
              {"identifier":"4","label":"REGI","isVersionOf":"org/REGI","prefLabel":{"fr":"Commission de la politique régionale"},"classification":"def/ep-entities/COMMITTEE_PARLIAMENTARY_STANDING","temporal":{"startDate":"2002-01-17"}},
              {"identifier":"5","label":"REGI","isVersionOf":{"id":"org/REGI"},"prefLabel":{"fr":"Commission du développement régional"},"classification":"def/ep-entities/COMMITTEE_PARLIAMENTARY_STANDING","temporal":{"startDate":"2024-07-16"}}]}
            """).Cast<OrgMention>().ToArray();
        Assert.Empty(bodies[0].Identifiers.Intersect(bodies[1].Identifiers));
        Assert.Contains(new("europarl:organe", "REGI"), bodies[2].Identifiers.Intersect(bodies[4].Identifiers));
        Assert.Equal("2024-07-16", bodies[4].Attributes["depuis"]);
    }

    [Fact]
    public async Task TheFilesAskForSeveralNumbersAtOnce()
    {
        const string api = "https://data.europarl.europa.eu/api/v2/";
        var web = new FakeWeb();
        web.Pages[api + "meps?format=application%2Fld%2Bjson&country-of-representation=FR&offset=0&limit=5000"] = """{"data":[{"identifier":"100"},{"identifier":"20"}]}""";
        web.Pages[api + "corporate-bodies?format=application%2Fld%2Bjson&offset=0&limit=20000"] =
            """{"data":[{"identifier":"7","classification":"def/ep-entities/EU_POLITICAL_GROUP"},{"identifier":"8","classification":"def/ep-entities/NATIONAL_POLITICAL_GROUP"},{"identifier":"9","classification":"def/ep-entities/WORKING_GROUP"}]}""";
        var files = await new ParlementEuropeen().ListAsync(new HttpClient(web), default);
        Assert.Equal([("deputes-1", api + "meps/20,100?format=application%2Fld%2Bjson"), ("organes-1", api + "corporate-bodies/7?format=application%2Fld%2Bjson&language=fr")], files.Select(f => (f.ExternalId, f.Url)));
    }

    // Le fichier d'un élu ne donne que le numéro de l'organe : la fonction va à l'organe que nomme l'autre fichier.
    [Fact]
    public async Task AFunctionReachesTheBodyCitedByItsNumberAlone()
    {
        await using var fixture = await Fixture.CreateAsync();
        foreach (var (path, query, more) in new[] { ("meps", "&country-of-representation=FR&offset=0&limit=5000", ""), ("corporate-bodies", "&offset=0&limit=20000", "&language=fr") })
            foreach (var file in Directory.GetFiles(Path.Combine(Folder, path)).Select(f => Path.GetFileName(f)))
                fixture.Web.Pages[$"https://data.europarl.europa.eu/api/v2/{(file == "index.html" ? path : $"{path}/{file}")}?format=application%2Fld%2Bjson{(file == "index.html" ? query : more)}"] = File.ReadAllText(Path.Combine(Folder, path, file));
        Assert.Null(Assert.Single(await fixture.FetchAsync(true, new ParlementEuropeen())).Error);
        await fixture.ReadAsync(new ParlementEuropeen());
        await fixture.BuildAsync();
        Assert.Equal(["Commission de la sécurité et de la défense"], await fixture.ReadAsync<string>("SELECT o.name FROM live.episode e JOIN live.org o ON o.id = e.org_id WHERE e.starts_raw = '2025-01-23' AND e.ends_raw IS NULL"));
        Assert.Equal(["international établi"], await fixture.ReadAsync<string>("SELECT DISTINCT sector || ' ' || sector_level FROM live.org"));
        Assert.Equal(0, Assert.Single(await fixture.ReadAsync<long>("SELECT count(*) FROM live.episode WHERE org_id IS NULL")));
        Assert.Equal(0, Assert.Single(await fixture.ReadAsync<long>("SELECT count(*) FROM live.search_entry WHERE text ~ '^[0-9]*$'")));
    }

    private static Row[] Read(string file, string json) =>
        [.. new ParlementEuropeen().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), new(file, "https://exemple.test", new(2026, 12, 26)))];
}
