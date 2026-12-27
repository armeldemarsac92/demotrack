using System.IO.Compression;
using System.Net;
using System.Text;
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
        Assert.Equal(["Exemple, \"Fille\" SAS|siren:111111111,lei:FILLE", "Exemple Holding|siren:222222222,lei:HOLDING", "Example Inc.|lei:MERE"],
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
