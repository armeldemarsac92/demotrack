using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

// Extraits réels du jeu d'exemple : Dominique Voynet et Marie-Arlette Carlotti.
public sealed class ParlementEuropeenTests
{
    private static readonly string Folder = Path.Combine(SchemaTests.Root(), "backend", "Exemple", "data.europarl.europa.eu", "api", "v2");
    private static readonly Row[] People = Read("deputes-1", File.ReadAllText(Path.Combine(Folder, "meps", "1839,2031")));

    [Fact]
    public void AMandateIsReadOnceAndHeldAtTheParliament()
    {
        var mandates = People.OfType<Claim>().Where(c => c.Kind == "mandat" && c.Person!.FamilyName == "Carlotti").ToArray();
        Assert.Equal(["1996-07-20 1999-07-19", "1999-07-20 2004-07-19", "2004-07-20 2009-07-13"], mandates.Select(c => $"{c.Starts!.Raw} {c.Ends!.Raw}").Order());
        Assert.All(mandates, c => Assert.Equal(("Député européen", Dila.EuropeanParliament, new Identifier("europarl", "2031")), (c.Title, c.Org!.Identifiers.Single(), c.Person!.Identifiers.Single())));
        Assert.DoesNotContain(People.OfType<Claim>(), c => c.Title == "Membre" && c.Org!.Label == "Parlement européen");
        Assert.Contains(People.OfType<Claim>(), c => c.Title == "Vice-président" && c.Starts!.Raw == "2004-09-15");
        Assert.Equal(People.OfType<Claim>().Count(), People.OfType<Claim>().Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public void ANationalPartyIsNotRead()
    {
        var rows = Read("deputes-1", """
            {"data":[{"identifier":"1","givenName":"Anne","familyName":"Exemple","hasMembership":[
              {"identifier":"1-f-1","memberDuring":{"startDate":"2024-07-16"},"organization":"org/9","role":"def/ep-roles/MEMBER","membershipClassification":"def/ep-entities/NATIONAL_POLITICAL_GROUP"}]}]}
            """);
        Assert.Empty(rows.OfType<Claim>());
        Assert.Single(rows.OfType<OrgMention>());
        Assert.Equal("appartenance à un parti national, non lue", Assert.Single(rows.OfType<Rejection>()).Reason);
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
            """{"data":[{"identifier":"7","classification":"def/ep-entities/EU_POLITICAL_GROUP"},{"identifier":"8","classification":"def/ep-entities/NATIONAL_POLITICAL_GROUP"}]}""";
        var files = await new ParlementEuropeen().ListAsync(new HttpClient(web), default);
        Assert.Equal([("deputes-1", api + "meps/20,100?format=application%2Fld%2Bjson"), ("organes-1", api + "corporate-bodies/7?format=application%2Fld%2Bjson&language=fr")], files.Select(f => (f.ExternalId, f.Url)));
    }

    private static Row[] Read(string file, string json) =>
        [.. new ParlementEuropeen().Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), new(file, "https://exemple.test", new(2026, 12, 26)))];
}
