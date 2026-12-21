using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class CareerSearchTests
{
    [Fact]
    public void CorroborationRequiresALaterAttestationAndDoesNotInventAStart()
    {
        var query = new CanonicalSearch.Query(null, null, null, null, null, null, null, null, "cabinet-to-lobbying");
        var selection = new CareerSelection(query, null);
        var holder = Guid.NewGuid();
        var former = new CareerRole(1, holder, null, null, null, "cabinet", "ministerial_cabinet", "ended",
            "official_record", "office", "cabinet", null, null, new DateTime(2020, 1, 1), null, "year",
            null, null, false, null, null);
        var employment = former with
        {
            Id = 2,
            Kind = "professional_affiliation",
            Status = "observed_current",
            End = null,
            EndPrecision = null,
            Source = "work",
            SourceKey = "earlier",
            Observed = new DateTime(2020, 9, 1),
            Episode = 2
        };
        var registry = employment with { Id = 3, Kind = "lobbying_representative", Source = "registry", Episode = 3 };
        var support = new CareerSupport(holder, holder, 1, 2, 3, null);

        Assert.Null(selection.Find([former, employment, registry], [support]));
        employment = employment with { Observed = new DateTime(2021, 2, 1) };
        var newer = employment with { Id = 4, SourceKey = "later", Observed = new DateTime(2022, 1, 1), Episode = 4 };
        var other = support with { Employment = 4 };
        var first = selection.Find([former, employment, newer, registry], [support, other]);
        var reversed = selection.Find([registry, newer, employment, former], [other, support]);
        Assert.NotNull(first);
        Assert.NotNull(reversed);
        Assert.Equal(first.Roles, reversed.Roles);
        Assert.Equal(newer, first.Roles[1]);
        Assert.Null(first.Roles[1].Start);
        Assert.Null(selection.Find([former, employment, registry with { Kind = "registered_management" }], [support]));
    }

    [Fact]
    public void InstitutionalRolesRequireDistinctPublicOfficesAcrossEditions()
    {
        var query = new CanonicalSearch.Query(null, null, null, null, null, null, null, null, "institutional");
        var selection = new CareerSelection(query, null);
        var role = new CareerRole(1, Guid.NewGuid(), Guid.NewGuid(), "chamber", null, "membre",
            "parliamentary_mandate", "unknown", "official_record", "assemblee", "mandat", "public",
            null, null, null, null, null, null, false, new DateTime(2025, 1, 1), null);
        var archive = role with { Id = 2, Episode = 2, Source = "assemblee-archives", OrganizationId = Guid.NewGuid() };

        Assert.Null(selection.Find([role, archive], []));
        Assert.Null(selection.Find([role, archive with { NormalizedTitle = "député" }], []));
        var other = archive with { OrganizationKey = "commission" };
        Assert.NotNull(selection.Find([role, other], []));
        var unclassified = other with { OfficeSector = "unknown" };
        Assert.Null(selection.Find([role, unclassified], []));
        var mixed = new CareerSelection(query with { Career = "mixed" }, null);
        var company = role with { Kind = "management", OfficeSector = "private" };
        Assert.Null(mixed.Find([unclassified, company], []));
    }

    [Fact]
    public void OnlyCurrentRolesAreDatedByTheObservation()
    {
        var role = new CareerRole(1, Guid.NewGuid(), null, null, null, "membre",
            "documented_position", "unknown", "official_record", "source", "position", "private",
            null, null, null, null, null, null, false, new DateTime(2025, 1, 1), null);

        Assert.True(role.InPeriod(null, null));
        Assert.False(role.InPeriod(2025, 2025));
        Assert.True((role with { Status = "observed_current" }).InPeriod(2025, 2025));
    }

    [PostgreSqlFact]
    public Task CareerSearchRequiresDistinctPublicRolesAndConservativeTemporalOrder() =>
        WithDatabase(async (dataSource, _) =>
        {
            var day = new DateOnly(2025, 1, 1);
            ObservationEvidence Evidence(string id, string kind = "official_record") => new(id, "page 1", kind, day, []);
            var document = new ObservationDocument("career-test", "1", "Test", "Document",
                "https://example.test/career", "Test", DateTimeOffset.UtcNow, day, new string('a', 64));
            var source = "career-test";
            var snapshot = new ObservationSnapshot(source, document,
                [
                    new PersonObservation(Evidence("person"), "p", "Camille", "Exemple"),
                    new OrganizationObservation(Evidence("office"), "o", "Service public", "administrative_service", "public", null, [], []),
                    new OrganizationObservation(Evidence("office2"), "o2", "Second service", "administrative_service", "public", null, [], []),
                    new OrganizationObservation(Evidence("company"), "c", "Entreprise", "documented_organization", "private", null, [], []),
                    new PositionObservation(Evidence("first"), "p", "o", "Direction", "administrative_assignment", "ended",
                        new DateOnly(2017,1,1), new DateOnly(2019,1,1), EffectiveToPrecision: "year"),
                    new PositionObservation(Evidence("second"), "p", "o2", "Mandat", "administrative_assignment", "ended",
                        new DateOnly(2017,1,1), new DateOnly(2018,1,1)),
                    new PositionObservation(Evidence("private","declaration"), "p", "c", "Conseil", "consulting", "unknown",
                        new DateOnly(2020,1,1)),
                    new PersonObservation(Evidence("otherperson"), "q", "Alex", "Exemple"),
                    new PositionObservation(Evidence("sameyear"), "q", "o", "Direction", "administrative_assignment", "ended",
                        new DateOnly(2018,1,1), new DateOnly(2020,1,1), EffectiveToPrecision: "year"),
                    new PositionObservation(Evidence("overlap","declaration"), "q", "c", "Conseil", "consulting", "unknown",
                        new DateOnly(2020,6,1)),
                    new PersonObservation(Evidence("lobbyist"), "l", "Claude", "Test"),
                    new OrganizationObservation(Evidence("registrant"), "r", "Registrant", "registered_interest_organization", "unknown", null, [], []),
                    new PositionObservation(Evidence("cabinet"), "l", "o", "Cabinet", "ministerial_cabinet", "ended",
                        new DateOnly(2017,1,1), new DateOnly(2018,1,1)),
                    new PositionObservation(Evidence("collaboration"), "l", "o2", "Collaboration", "parliamentary_collaboration", "ended",
                        new DateOnly(2018,1,1), new DateOnly(2019,1,1)),
                    new PositionObservation(Evidence("lobbying","declaration"), "l", "r", "Représentation", "lobbying_representative", "unknown",
                        new DateOnly(2020,1,1)),
                    new PersonObservation(Evidence("unknownholder"), "u", "Autre", "Test"),
                    new PositionObservation(Evidence("unknowncabinet"), "u", "o", "Cabinet", "ministerial_cabinet", "ended",
                        new DateOnly(2017,1,1), new DateOnly(2018,1,1)),
                    new PositionObservation(Evidence("unknownregistration","declaration"), "u", "r", "Représentation",
                        "lobbying_representative", "unknown"),
                    new PersonObservation(Evidence("reverseholder"), "v", "Camille", "Inverse"),
                    new PositionObservation(Evidence("reversework","declaration"), "v", "c", "Conseil", "consulting", "ended",
                        new DateOnly(2017,1,1), new DateOnly(2018,1,1)),
                    new PositionObservation(Evidence("reverseoffice"), "v", "o", "Direction", "administrative_assignment", "unknown",
                        new DateOnly(2020,1,1)),
                ], 1, 0, new Dictionary<string, int> { ["position"] = 5 });
            var store = new SnapshotStore(dataSource);
            async Task PublishAsync(ObservationSnapshot input)
            {
                var accepted = await store.AcceptAsync(input, default);
                Assert.Equal("accepted", accepted.Outcome);
                await new IdentityProjection(dataSource).ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision), default);
            }
            await PublishAsync(snapshot);
            const string other = "independent-test";
            await PublishAsync(new ObservationSnapshot(other, document with
            {
                ExternalId = other,
                Url = "https://example.test/other",
                Sha256 = new string('b', 64)
            }, [
                new PersonObservation(Evidence("lobbyist"), "l", "Dominique", "Test"),
                new OrganizationObservation(Evidence("office"), "o", "Assemblée", "administrative_service", "public", null, [], []),
                new OrganizationObservation(Evidence("registrant"), "r", "Union", "registered_interest_organization", "unknown", null, [], []),
                new PositionObservation(Evidence("collaboration"), "l", "o", "Collaboration", "parliamentary_collaboration", "ended",
                    new DateOnly(2017, 1, 1), new DateOnly(2018, 1, 1)),
                new PositionObservation(Evidence("lobbying", "declaration"), "l", "r", "Représentation", "lobbying_representative",
                    "unknown", new DateOnly(2020, 1, 1))
            ], 1, 0, new Dictionary<string, int> { ["position"] = 2 }));
            await using var api = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
            async Task<JsonElement[]> Search(string query, bool legacy = false) =>
                (await client.GetFromJsonAsync<JsonElement>((legacy ? "/api/search?" : "/api/canonical/search?") + query))
                    .GetProperty("items").EnumerateArray().ToArray();

            Assert.Equal(2, (await Search("career=mixed&q=Exemple")).Length);
            var transition = Assert.Single(await Search("career=public-to-private&q=Exemple"));
            Assert.Equal("Camille Exemple", transition.GetProperty("name").GetString());
            var details = transition.GetProperty("positions").EnumerateArray().ToArray();
            Assert.Equal("2019", details[0].GetProperty("effectiveTo").GetString());
            Assert.Equal("declaration", details[1].GetProperty("assertionKind").GetString());
            Assert.Empty(await Search("career=private-to-public&q=Exemple"));
            Assert.Single(await Search("career=private-to-public&q=Inverse"));
            var firstPage = await client.GetFromJsonAsync<JsonElement>("/api/canonical/search?career=mixed&q=Exemple&limit=1");
            var next = firstPage.GetProperty("next").GetString();
            Assert.NotNull(next);
            Assert.NotEqual(firstPage.GetProperty("items")[0].GetProperty("id").GetGuid(),
                Assert.Single(await Search($"career=mixed&q=Exemple&after={next}")).GetProperty("id").GetGuid());
            Assert.Single(await Search("career=institutional&proofNature=official_record"));
            Assert.Empty(await Search("career=institutional&sector=private"));
            Assert.Single(await Search("career=public-to-private&organizationId=c"));
            Assert.Single(await Search("career=public-to-private&roleKind=consulting&fromYear=2020&toYear=2020", legacy: true));
            Assert.Single(await Search("career=cabinet-to-lobbying"));
            var collaborations = await Search("career=collaboration-to-lobbying");
            Assert.Equal(2, collaborations.Length);
            Assert.Single(await Search($"career=collaboration-to-lobbying&source={other}&roleKind=lobbying_representative&proofNature=declaration"));
            Assert.Empty(await Search("career=collaboration-to-lobbying&roleKind=parliamentary_collaboration&proofNature=declaration"));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/canonical/search?career=mixed&fromYear=2021&toYear=2020")).StatusCode);

            await store.WithdrawAsync(source, "observation", "private", default);
            Assert.Empty(await Search("career=public-to-private&q=Exemple"));
            Assert.Single(await Search("career=mixed&q=Exemple"));
            await store.WithdrawAsync(source, "observation", "lobbying", default);
            Assert.Empty(await Search("career=cabinet-to-lobbying"));
            var remaining = Assert.Single(await Search("career=collaboration-to-lobbying"));
            Assert.Equal("Dominique Test", remaining.GetProperty("name").GetString());
            foreach (var role in remaining.GetProperty("positions").EnumerateArray())
            {
                Assert.Equal(other, role.GetProperty("source").GetString());
                Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/canonical/sources/" + role.GetProperty("sourceReference").GetString())).StatusCode);
            }
        });
}
