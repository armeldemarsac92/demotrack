using System.IO.Compression;
using System.Net;
using System.Text;
using Demotrack.Core.Api;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Xunit;

namespace Demotrack.Tests.Core;

public sealed class GroupesTests
{
    private const string Links = """
        "Relationship.StartNode.NodeID","Relationship.EndNode.NodeID","Relationship.RelationshipType","Relationship.RelationshipStatus","Relationship.Period.1.periodType","Relationship.Period.1.startDate","Relationship.Period.2.periodType","Relationship.Period.2.startDate","Registration.LastUpdateDate"
        "FILLE","MERE","IS_ULTIMATELY_CONSOLIDATED_BY","ACTIVE","RELATIONSHIP_PERIOD","2001-01-01T00:00:00Z","","","2026-05-02T08:00:00Z"
        "FILLE","HOLDING","IS_DIRECTLY_CONSOLIDATED_BY","ACTIVE","ACCOUNTING_PERIOD","2025-01-01T00:00:00Z","RELATIONSHIP_PERIOD","2014-03-31T00:00:00.000+02:00","2026-05-02T08:00:00Z"
        "HOLDING","MERE","IS_ULTIMATELY_CONSOLIDATED_BY","ACTIVE","RELATIONSHIP_PERIOD","2010-06-01T00:00:00Z","","","2025-01-09T08:00:00Z"
        "MERE","HOLDING","IS_DIRECTLY_CONSOLIDATED_BY","INACTIVE","RELATIONSHIP_PERIOD","2000-01-01T00:00:00Z","","","2020-01-01T08:00:00Z"
        "FILLE","FONDS","IS_FUND-MANAGED_BY","ACTIVE","RELATIONSHIP_PERIOD","2000-01-01T00:00:00Z","","","2020-01-01T08:00:00Z"
        "AILLEURS","MERE","IS_DIRECTLY_CONSOLIDATED_BY","ACTIVE","RELATIONSHIP_PERIOD","2000-01-01T00:00:00Z","","","2020-01-01T08:00:00Z"
        "VILLE","ETAT","IS_DIRECTLY_CONSOLIDATED_BY","ACTIVE","RELATIONSHIP_PERIOD","2000-01-01T00:00:00Z","","","2020-01-01T08:00:00Z"
        "PORT","ETAT","IS_DIRECTLY_CONSOLIDATED_BY","ACTIVE","RELATIONSHIP_PERIOD","2000-01-01T00:00:00Z","","","2020-01-01T08:00:00Z"
        """;

    private const string Names = """
        "LEI","Entity.LegalName","Entity.LegalAddress.Country","Entity.RegistrationAuthority.RegistrationAuthorityID","Entity.RegistrationAuthority.RegistrationAuthorityEntityID","Entity.EntityCategory"
        "FILLE","Exemple, ""Fille""
        SAS","FR","RA000189","111 111 111","GENERAL"
        "HOLDING","Exemple Holding","FR","RA000192","222222222","GENERAL"
        "MERE","Example Inc.","US","RA000602","333333333","GENERAL"
        "AILLEURS","Ailleurs","FR","RA000189","444444444","GENERAL"
        "VILLE","Commune d'Exemple","FR","RA000189","555555555","RESIDENT_GOVERNMENT_ENTITY"
        "PORT","Port d'Exemple","FR","RA000189","666666666","GENERAL"
        "ETAT","Présidence","FR","RA000189","777777777","RESIDENT_GOVERNMENT_ENTITY"
        "INCONNUE","Sans lien","FR","RA000189","888888888","GENERAL"
        """;

    [Fact]
    public async Task ClimbsFromAKnownCompanyToTheHeadOfItsGroup()
    {
        var rows = await ReadAsync("111111111");
        Assert.Equal(["Exemple, \"Fille\" SAS|siren:111111111", "Exemple Holding|siren:222222222", "Example Inc.|lei:MERE"],
            rows.OfType<OrgMention>().Select(m => $"{m.Label}|{string.Join(',', m.Identifiers.Select(i => $"{i.Authority}:{i.Value}"))}"));
        Assert.Equal(["Exemple, \"Fille\" SAS>Exemple Holding|2014-03-31|direct|2026-05-02", "Exemple Holding>Example Inc.|2010-06-01|ultime|2025-01-09"],
            rows.OfType<Claim>().Select(c => $"{c.Org!.Label}>{c.OtherOrg!.Label}|{c.Starts!.Raw}|{c.Attributes[Groupes.Direct]}|{c.Attributes[Groupes.Updated]}"));
        Assert.All(rows.OfType<Claim>(), c => Assert.StartsWith("https://search.gleif.org/#/record/", c.Attributes["page"]));
    }

    [Theory]
    [InlineData("555555555")]
    [InlineData("666666666")]
    [InlineData("888888888")]
    [InlineData("333333333")]
    public async Task AnAdministrationIsNotTheHeadOfAGroup(string siren) => Assert.Empty(await ReadAsync(siren));

    // Un registre d'une ligne par lien : « fille;mère ».
    private sealed class Registry(string url, DateOnly on) : Source
    {
        internal override string Name => "groupes";
        internal override string License => "CC0 1.0";
        internal override int ReaderVersion => 1;
        internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>([new("registre", url, on)]);

        internal override IEnumerable<Row> Read(Stream content, Edition edition)
        {
            foreach (var link in new StreamReader(content).ReadToEnd().Split('\n').Select(l => l.Split(';')))
            {
                var (child, parent) = (Company(link[0]), Company(link[1]));
                yield return child;
                yield return parent;
                yield return new Claim(link[0], link[0], $"{link[0]} : comptes consolidés par {link[1]}", Groupes.Kind) { Org = child, OtherOrg = parent, Attributes = Attributes((Groupes.Direct, "direct"), (Groupes.Updated, "2026-05-02")) };
            }
            static OrgMention Company(string name) => new(name, name, name, name) { Identifiers = [new("lei", name)] };
        }
    }

    [Fact]
    public async Task ALinkMissingFromTheLatestEditionIsStillShownWithTheDayItWasLastSeen()
    {
        await using var fixture = await Fixture.CreateAsync();
        await DeliverAsync("Fille Une;Mere Fictive\nFille Deux;Mere Fictive", 1);
        Assert.Equal(["Mere Fictive|"], await ShownAsync("Fille Une", g => g.Parents));
        await DeliverAsync("Fille Une;Autre Mere\nFille Trois;Mere Fictive", 8);
        // La mère actuelle d'abord, puis celle que le registre ne donne plus.
        Assert.Equal(["Autre Mere|", "Mere Fictive|2026-12-01"], await ShownAsync("Fille Une", g => g.Parents));
        Assert.Equal(["Mere Fictive|2026-12-01"], await ShownAsync("Fille Deux", g => g.Parents));
        Assert.Equal(["Fille Trois|", "Fille Deux|2026-12-01", "Fille Une|2026-12-01"], await ShownAsync("Mere Fictive", g => g.Children));
        // Le registre ne donne plus aucun de ces liens : ils ne redeviennent pas actuels.
        await DeliverAsync("Fille Quatre;Autre Mere\nFille Cinq;Mere Neuve", 15);
        Assert.Equal(["Mere Fictive|2026-12-08"], await ShownAsync("Fille Trois", g => g.Parents));

        // Une édition lue dont le calcul n'est pas encore en ligne ne change rien aux fiches.
        await DeliverAsync("Fille Quatre;Autre Mere\nFille Cinq;Mere Neuve", 22, build: false);
        Assert.Equal(["Autre Mere|"], await ShownAsync("Fille Quatre", g => g.Parents));

        async Task DeliverAsync(string content, int day, bool build = true)
        {
            var source = new Registry($"https://exemple.test/groupes/{day}", new(2026, 12, day));
            fixture.Web.Pages[$"https://exemple.test/groupes/{day}"] = content;
            Assert.Null(Assert.Single(await fixture.FetchAsync(true, source)).Error);
            Assert.Null(Assert.Single(await fixture.ReadAsync(source)).Error);
            if (build)
                await fixture.BuildAsync();
        }

        async Task<string[]> ShownAsync(string name, Func<CompaniesShown, CompanyShown[]> side)
        {
            var id = Assert.Single(await fixture.ReadAsync<Guid>($"SELECT id FROM live.org WHERE name = '{name}'"));
            await using var db = await fixture.Database.Source.OpenConnectionAsync();
            return [.. side((await Demotrack.Core.Api.Groups.ReadAsync(db, id, default))!).Select(c => $"{c.Name}|{c.Left:yyyy-MM-dd}")];
        }
    }

    private static async Task<Row[]> ReadAsync(string siren)
    {
        using var client = new HttpClient(new Files(new()
        {
            ["/api/v2/golden-copies/publishes/latest"] = Encoding.UTF8.GetBytes("""
                { "data": { "publish_date": "2026-12-27 08:00:00", "rr": { "full_file": { "csv": { "url": "https://goldencopy.gleif.org/rr.zip" } } }, "lei2": { "full_file": { "csv": { "url": "https://goldencopy.gleif.org/lei2.zip" } } } } }
                """),
            ["/rr.zip"] = Zip(Links), ["/lei2.zip"] = Zip(Names)
        }));
        var source = new Groupes();
        var file = Assert.Single(await source.ListAsync(client, default));
        Assert.Equal(new DateOnly(2026, 12, 27), file.PublishedOn);
        await using var content = await source.OpenAsync(client, file, default);
        return [.. source.Read(content, new(file.ExternalId, file.Url, file.PublishedOn!.Value) { Kept = new HashSet<string> { siren } })];
    }

    private static byte[] Zip(string text)
    {
        using var file = new MemoryStream();
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(archive.CreateEntry("fichier.csv").Open()))
            writer.Write(text);
        return file.ToArray();
    }

    private sealed class Files(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[request.RequestUri!.AbsolutePath]) });
    }
}
