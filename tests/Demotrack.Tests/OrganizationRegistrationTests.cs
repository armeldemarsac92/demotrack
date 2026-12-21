using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class OrganizationRegistrationTests
{
    [PostgreSqlFact]
    public async Task OfficialRegistrationUnifiesPublicOrganizationReadsInEitherPublicationOrder()
    {
        await Check(false);
        await Check(true);

        static Task Check(bool reverse) => WithDatabase(async (dataSource, db) =>
        {
            const string authority = "registre-fictif", identifier = "27-A";
            const string primarySource = "collection-z", peerSource = "collection-a", copySource = "collection_c";
            const string sharedKey = "office-27", copyKey = "office-agence-27";
            const string primaryName = "Bureau des marées", primaryRole = "Direction", peerRole = "Secrétariat", copyRole = "Inspection";
            var registration = new RegisterEntry(authority, identifier, true);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            Task<Guid> Primary() => Publish(dataSource, primarySource, sharedKey, primaryName, primaryRole, 'a', registration);
            Task<Guid> Peer() => Publish(dataSource, peerSource, sharedKey, "Service des marées", peerRole, 'b', registration with { IsPrimary = false });
            Guid primary, peer;
            if (reverse)
            {
                peer = await Peer();
                primary = await Primary();
            }
            else
            {
                primary = await Primary();
                peer = await Peer();
            }

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Task<JsonElement> Get(string path) => http.GetFromJsonAsync<JsonElement>(path);
            string Profile(string key) => "/api/organizations/" + key;
            static string?[] Roles(JsonElement rows) => rows.EnumerateArray().Select(row => row.GetProperty("title").GetString()).Order().ToArray();
            async Task AssertGroup(Guid root, params Guid[] members)
            {
                var groups = (await db.QueryAsync<(Guid Root, Guid[] Members)>("""
                    SELECT visible.entity_id, incidence.members
                    FROM unnest(@members) member(id)
                    CROSS JOIN LATERAL read_model.resolve_public_graph_node(member.id) visible
                    CROSS JOIN LATERAL read_model.graph_incidence(visible.entity_id, visible.kind, 0) incidence
                    """, new { members })).ToArray();
                Assert.Equal(members.Length, groups.Length);
                Assert.All(groups, group =>
                {
                    Assert.Equal(root, group.Root);
                    Assert.Equal(members.Order(), group.Members.Order());
                });
            }
            async Task AssertProfile(string key, params string[] roles)
            {
                var profile = await Get(Profile(key));
                Assert.Equal(primaryName, profile.GetProperty("name").GetString());
                Assert.Equal(roles.Order(), Roles(profile.GetProperty("positions")));
                Assert.Equal(roles.Order(), Roles((await Get(Profile(key) + "/career")).GetProperty("items")));
            }

            // The historical page used to combine both roles while the graph returned separate roots.
            await AssertProfile(sharedKey, primaryRole, peerRole);
            await AssertGroup(primary, primary, peer);
            const string exclusion = """
                [{"kind":"organization","left":{"source":"collection-z","sourceEntityId":"office-27"},
                  "right":{"source":"collection-a","sourceEntityId":"office-27"},"reason":"Organismes distincts"}]
                """;
            var exclusions = new IdentityExclusions(dataSource);
            Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(exclusion), default));
            await AssertGroup(primary, primary);
            await AssertGroup(peer, peer);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Profile(sharedKey))).StatusCode);
            Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(exclusion), default));
            await AssertGroup(primary, primary, peer);

            var copy = await Publish(dataSource, copySource, copyKey, "Annexe des marées", copyRole, 'c', registration with { IsPrimary = false });
            await AssertGroup(primary, primary, peer, copy);
            // A third witness with a different technical key enriches the same public profile.
            await AssertProfile(sharedKey, primaryRole, peerRole, copyRole);
            await AssertProfile(copyKey, primaryRole, peerRole, copyRole);
            var search = await Get("/api/canonical/search?q=annexe&kind=organization");
            Assert.Equal(primary, Assert.Single(search.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            var graph = await Get($"/api/canonical/graph/{copy}/neighbors?view=summary");
            Assert.Equal(3, graph.GetProperty("items").GetArrayLength());
            var positions = await Get($"/api/canonical/entities/{copy}/positions");
            Assert.Equal(3, positions.GetProperty("items").GetArrayLength());
            var identity = await Get($"/api/canonical/entities/{copy}/identity");
            Assert.Equal(primary, identity.GetProperty("canonicalId").GetGuid());
            var links = identity.GetProperty("links").EnumerateArray().ToArray();
            Assert.Equal(new[] { peer, copy }.Order(), links.Select(link => link.GetProperty("aliasId").GetGuid()).Order());
            var proofs = new Dictionary<string, string>();
            foreach (var link in links)
            {
                Assert.Equal("official_organization_registration", link.GetProperty("method").GetString());
                Assert.Equal(primary, link.GetProperty("canonicalId").GetGuid());
                var sources = link.GetProperty("sources").EnumerateArray().ToArray();
                var hashes = sources.Select(source => source.GetProperty("sha256").GetString()).ToArray();
                Assert.Contains(new string('a', 64), hashes);
                Assert.Contains(new string(link.GetProperty("aliasId").GetGuid() == peer ? 'b' : 'c', 64), hashes);
                foreach (var source in sources)
                {
                    Assert.Equal("ligne organisme", source.GetProperty("locator").GetString());
                    var sha256 = source.GetProperty("sha256").GetString()!;
                    var reference = source.GetProperty("sourceReference").GetString()!;
                    if (proofs.TryAdd(sha256, reference))
                        await AssertPublishedProofAsync(http, reference, sha256, "ligne organisme");
                }
            }
            Assert.Equal(3, proofs.Count);

            // A revocation concerns the canonical type, even if a person has the same local key.
            Assert.Equal(3, await exclusions.ApplyAsync(false, $"canonical:organization:{sharedKey}", default));
            foreach (var member in new[] { primary, peer, copy })
                await AssertGroup(member, member);
            Assert.Equal(0, await exclusions.ApplyAsync(true, $"canonical:person:{sharedKey}", default));
            Assert.Equal(3, await exclusions.ApplyAsync(true, copy.ToString(), default));
            await AssertGroup(primary, primary, peer, copy);

            // A record with no public proof reference must not contribute its role to a public group.
            var privateKey = await Publish(dataSource, "non:addressable", "internal-27", primaryName, "Gestion interne",
                'f', registration with { IsPrimary = false });
            await AssertGroup(privateKey, privateKey);
            await AssertGroup(primary, primary, peer, copy);
            await AssertProfile(sharedKey, primaryRole, peerRole, copyRole);

            // A number is scoped to its issuing authority. A second primary of the same register is ambiguous.
            var other = await Publish(dataSource, "collection-other", "other-27", primaryName, "Accueil", 'd', new("autre-registre", identifier, true));
            await AssertGroup(other, other);
            await AssertGroup(primary, primary, peer, copy);
            var competitor = await Publish(dataSource, "collection-d", "competing-27", primaryName, "Gestion", 'e', registration);
            foreach (var member in new[] { primary, peer, copy, competitor })
                await AssertGroup(member, member);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Profile(sharedKey))).StatusCode);
            var unresolved = await Get($"/api/canonical/entities/{peer}/identity");
            Assert.Equal("ambiguous", unresolved.GetProperty("state").GetString());
            Assert.Empty(unresolved.GetProperty("links").EnumerateArray());
            await store.WithdrawAsync("collection-d", "document", "edition:collection-d", default);
            await AssertGroup(primary, primary, peer, copy);
            Assert.True(await projection.RebuildAsync(peerSource, default));
            await AssertGroup(primary, primary, peer, copy);

            await store.WithdrawAsync(copySource, "document", $"edition:{copySource}", default);
            await AssertGroup(primary, primary, peer);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + proofs[new string('c', 64)])).StatusCode);
            await store.WithdrawAsync(peerSource, "observation", "organization", default);
            await AssertGroup(primary, primary);
            Assert.True(await projection.RebuildAsync(peerSource, default));
            await AssertGroup(primary, primary);
            await AssertProfile(sharedKey, primaryRole);
        });
    }

    private static async Task<Guid> Publish(NpgsqlDataSource dataSource, string source, string key, string name, string role,
        char digest, RegisterEntry registration)
    {
        var date = new DateOnly(2026, 1, 1);
        ObservationEvidence Evidence(string id, string locator) => new(id, locator, "official_record", date, [], SourceRecordId: id);
        var document = new ObservationDocument($"edition:{source}", "1", $"Producteur {source}", "Annuaire fictif",
            $"https://example.test/{source}", "Licence ouverte", DateTimeOffset.UtcNow, date, new string(digest, 64));
        Observation[] observations =
        [
            new PersonObservation(Evidence("person", "ligne personne"), key, "Camille", $"Exemple {source}"),
            new OrganizationObservation(Evidence("organization", "ligne organisme"), key, name, "administrative_service",
                "public", null, [], [], OfficialId: registration),
            new PositionObservation(Evidence("role", "ligne fonction"), key, key, role,
                "administrative_assignment", "observed_current", date)
        ];
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        Assert.Equal("accepted", accepted.Outcome);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
        await using var db = await dataSource.OpenConnectionAsync();
        return await db.QuerySingleAsync<Guid>("""
            SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @key AND kind = 'organization'
            """, new { source, key });
    }
}
