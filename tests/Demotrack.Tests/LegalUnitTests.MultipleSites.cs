using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using static Demotrack.Tests.PostgreSqlTest;
using Xunit;

namespace Demotrack.Tests;

public sealed partial class LegalUnitTests
{
    [PostgreSqlFact]
    public Task DeuxInscriptionsConcurrentesSurDesSitesDifferentsRestentDistinctes() =>
        CorrespondanceMultisites(competitorFirst: true);

    [PostgreSqlFact]
    public Task UneInscriptionTardiveSurUnAutreSiteRetireLaCorrespondance() =>
        CorrespondanceMultisites(competitorFirst: false);

    private static Task CorrespondanceMultisites(bool competitorFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            var projection = new IdentityProjection(dataSource);
            const string anchor = "recueil", west = "inventaire-ouest", east = "inventaire-est";
            const string locator = "ligne organisme";
            var x = new OrganizationSite("institut-ouest.test", true);
            var y = new OrganizationSite("institut-est.test", true);
            var address = OrganizationAddress.From("17 rue des Marées", "44600", "Port fictif", "FR");

            static ObservationDocument Piece(string source) => Document(source, 1, $"https://{source}.test/registre");
            Task<Guid> Publish(string source, string authority, OrganizationSite[] sites, string[] identifiers)
            {
                var origin = new AttestationOrigin(authority, source, true);
                var entry = new OrganizationObservation(new(source, locator, "official_record", null, []),
                    source, "Institut des marées", "administrative_service", "public", null, [], identifiers)
                {
                    IdentifierOrigin = origin,
                    Presence = new(origin, OrganizationExtent.Whole, sites, address)
                };
                // Distinct positions reveal any incorrect attribution in the public graph.
                return PublishAsync(db, projection, source, Piece(source), entry, "",
                    new PersonObservation(new("titulaire", "ligne personne", "official_record", null, []),
                        "titulaire", "Alex", source),
                    new PositionObservation(new("fonction", "ligne fonction", "official_record", null, []),
                        "titulaire", source, "Fonction " + source, "administrative_assignment", "observed_current"));
            }
            Task<Guid> Competitor() => Publish(east, "annuaire-civil", [y], []);
            var alias = await Publish(west, "annuaire-civil", [x], []);
            var competitor = competitorFirst ? await Competitor() : Guid.Empty;
            var root = await Publish(anchor, "institution", [x, y], ["siren:123456782"]);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Task<JsonElement> Get(string path) => http.GetFromJsonAsync<JsonElement>("/api/canonical/" + path);
            Task<JsonElement> Identity(Guid id) => Get($"entities/{id}/identity");
            static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();
            static string? Reference(string source) => CanonicalReads.Reference("organization", source, 1, source);

            async Task AssertPieces(JsonElement pair, string first, string second)
            {
                Assert.Equal("organization_presence", pair.GetProperty("method").GetString());
                var pieces = pair.GetProperty("sources").EnumerateArray().ToArray();
                Assert.Equal(new[] { first, second }.Order(), pieces.Select(p => p.GetProperty("dataset").GetString()).Order());
                foreach (var piece in pieces)
                {
                    var source = piece.GetProperty("dataset").GetString()!;
                    var reference = piece.GetProperty("sourceReference").GetString();
                    Assert.Equal(Reference(source), reference);
                    Assert.Equal(Piece(source).Sha256, piece.GetProperty("sha256").GetString());
                    await AssertPublishedProofAsync(http, reference, Piece(source).Sha256, locator);
                }
            }

            async Task AssertSearch(params (string Source, Guid Id)[] expected)
            {
                const string search = "search?kind=organization&q=institut";
                var hits = (await Get(search)).GetProperty("items").EnumerateArray();
                Assert.Equal(expected.Select(p => p.Id).Distinct().Order(), hits.Select(Id).Order());
                foreach (var (source, id) in expected)
                {
                    var hit = Assert.Single((await Get(search + "&source=" + source)).GetProperty("items").EnumerateArray());
                    Assert.Equal(id, Id(hit));
                    var fact = Assert.Single(hit.GetProperty("matchedFacts").EnumerateArray());
                    Assert.Equal(source, fact.GetProperty("source").GetString());
                    Assert.Equal(Reference(source), fact.GetProperty("sourceReference").GetString());
                }
            }

            async Task AssertGraph(Guid id, Guid canonical, params string[] sources)
            {
                var graph = await Get($"graph/{id}/neighbors?neighborKind=person");
                Assert.Equal(canonical, Id(graph.GetProperty("root")));
                var edges = graph.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(sources.Select(source => "Fonction " + source).Order(),
                    edges.Select(edge => edge.GetProperty("summary").GetProperty("title").GetString()).Order());
                Assert.All(edges, edge => Assert.Equal(canonical, Id(edge.GetProperty("to"))));
            }

            async Task Confirmed()
            {
                var response = await Identity(alias);
                Assert.Equal(root, response.GetProperty("canonicalId").GetGuid());
                Assert.Equal("corroborated", response.GetProperty("state").GetString());
                Assert.Empty(response.GetProperty("candidates").EnumerateArray());
                var link = Assert.Single(response.GetProperty("links").EnumerateArray());
                Assert.Equal(alias, link.GetProperty("aliasId").GetGuid());
                await AssertPieces(link, anchor, west);
                await AssertSearch((anchor, root), (west, root));
                await AssertGraph(alias, root, anchor, west);
            }

            if (!competitorFirst)
            {
                await Confirmed();
                competitor = await Competitor();
            }

            async Task Ambiguous(Guid id, string source, params (Guid Id, string Source)[] expected)
            {
                var response = await Identity(id);
                Assert.Equal(id, response.GetProperty("canonicalId").GetGuid());
                Assert.Equal("ambiguous", response.GetProperty("state").GetString());
                Assert.Equal(id, Id(Assert.Single(response.GetProperty("identities").EnumerateArray())));
                Assert.Empty(response.GetProperty("links").EnumerateArray());
                var candidates = response.GetProperty("candidates").EnumerateArray().ToArray();
                Assert.Equal(expected.Select(p => p.Id).Order(), candidates.Select(Id).Order());
                foreach (var (candidate, other) in expected)
                    await AssertPieces(Assert.Single(candidates, p => Id(p) == candidate), source, other);
                await AssertGraph(id, id, source);
            }

            await Ambiguous(root, anchor, (alias, west), (competitor, east));
            await Ambiguous(alias, west, (root, anchor));
            await Ambiguous(competitor, east, (root, anchor));
            await AssertSearch((anchor, root), (west, alias), (east, competitor));

            await new SnapshotStore(dataSource).WithdrawAsync(east, "document", east, default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/entities/{competitor}/identity")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + Reference(east))).StatusCode);
            await Confirmed();
            Assert.True(await projection.RebuildAsync(anchor, default));
            await Confirmed();

            // The very same sites can corroborate several independent authorities.
            const string third = "repertoire";
            var other = await Publish(third, "tiers", [y], []);
            var links = (await Identity(root)).GetProperty("links").EnumerateArray().ToArray();
            Assert.Equal(2, links.Length);
            await AssertPieces(Assert.Single(links, p => p.GetProperty("aliasId").GetGuid() == other), anchor, third);
            await AssertSearch((anchor, root), (west, root), (third, root));
            await AssertGraph(other, root, anchor, west, third);
        });
}
