using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using static Demotrack.Tests.PostgreSqlTest;
using Xunit;

namespace Demotrack.Tests;

public sealed partial class LegalUnitTests
{
    [PostgreSqlFact]
    public Task LesCoordonneesIdentifientLOrganismeSansNumeroCommunEtSuiventLesRetraits() =>
        WithDatabase(async (dataSource, db) =>
        {
            var projection = new IdentityProjection(dataSource);
            var store = new SnapshotStore(dataSource);
            const string number = "123456782";
            var site = new OrganizationSite("institut.test", true);
            var address = OrganizationAddress.From("17, rue des Marées", "44600", "Port fictif", "FR")!;
            var contact = new OrganizationPresence(new("institution", "fiche", true), OrganizationExtent.Whole, [site], address);
            var holder = new OrganizationObservation(new("avis", "ligne 12", "declaration", null, []),
                "holder", "Institut des marées", "registered_interest_organization", "unknown", null, [], ["siren:" + number])
            {
                IdentifierOrigin = contact.Origin,
                Presence = contact
            };
            var office = new OrganizationObservation(new("notice", "ligne 3", "official_record", null, []),
                "office", "INSTITUT DES MAREES", "administrative_service", "public", null, [], [])
            {
                Presence = new(new("autorite", "avis", true), OrganizationExtent.Whole, [site],
                    OrganizationAddress.From("17 rue des Marees", "44600", "PORT FICTIF", "FR"))
            };
            Task<Guid> Publish(string source, int day, OrganizationObservation entry, string scope = "") =>
                PublishAsync(db, projection, source, Document(source, day, $"https://{source}.test/rep/{day}"), entry, scope);

            var directory = await Publish("inventaire", 1, office);
            var root = await Publish("recueil", 1, holder);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            static string Endpoint(Guid id) => $"/api/canonical/entities/{id}/identity";
            Task<JsonElement> Get(Guid id) => http.GetFromJsonAsync<JsonElement>(Endpoint(id));
            async Task Confirmed(Guid alias)
            {
                var response = await Get(alias);
                Assert.Equal(root, response.GetProperty("canonicalId").GetGuid());
                var link = Assert.Single(response.GetProperty("links").EnumerateArray(),
                    p => p.GetProperty("method").GetString() == "organization_presence");
                Assert.Equal(alias, link.GetProperty("aliasId").GetGuid());
                Assert.Equal(2, link.GetProperty("sources").GetArrayLength());
                Assert.DoesNotContain(address.Fingerprint, response.GetRawText());
                Assert.DoesNotContain("Port fictif", response.GetRawText());
                var graph = await new GraphIdentityReads(db, null, default).ResolveAsync([alias, root]);
                Assert.Equal(root, graph[alias].Id);
            }
            await Confirmed(directory);
            Assert.True(await projection.RebuildAsync("inventaire", default));
            await Confirmed(directory);

            // A shared site is not unique, even when the new service has no address.
            await Publish("autre", 1, office with
            {
                DisplayName = "Antenne",
                Presence = new(new("service", "local", true), OrganizationExtent.Subdivision, [site with { IsHomepage = false }], null)
            });
            Assert.Equal(directory, (await Get(directory)).GetProperty("canonicalId").GetGuid());
            await store.WithdrawAsync("autre", "observation", "notice", default);
            await Confirmed(directory);

            // The next edition still contains the withdrawn entry next to a public one.
            var other = office with
            {
                Evidence = office.Evidence with { ExternalId = "maintenu" },
                SourceEntityId = "maintenu",
                Presence = office.Presence with { Websites = [new OrganizationSite("tiers.test", false)] }
            };
            await PublishAsync(db, projection, "autre", Document("autre", 2, "https://autre.test/rep/2"), other, "", office);
            Assert.Single(await db.QueryAsync<long>("""
                SELECT p.observation_id FROM ingestion.organization_presence p
                JOIN ingestion.observation o ON o.id = p.observation_id
                JOIN ingestion.batch b ON b.id = o.batch_id
                WHERE b.source = 'autre' AND b.revision = 2 AND p.address_fingerprint IS NULL
                """));
            await Confirmed(directory);

            // The same subject can also have a checked registration.
            var unit = await Publish("index", 1, new OrganizationObservation(new("index", "fiche 7", "official_record", null, []),
                "unit", "Institut des marées", "legal_unit", "public", null, [], ["siren:" + number],
                SirenEvidence: SirenEvidence.Register)
            { IdentifierOrigin = new("greffe", "registre", true) }, number);
            Assert.Equal(root, (await Get(unit)).GetProperty("canonicalId").GetGuid());
            await Confirmed(directory);
            await store.WithdrawAsync("inventaire", "document", "inventaire", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Endpoint(directory))).StatusCode);
            Assert.Single((await Get(root)).GetProperty("links").EnumerateArray());

            // Another producer supplies a delimited record in the opposite order.
            var fields = "I-004|Institut des marées|https://institut.test|17 rue des Marées|44600|Port fictif|FR".Split('|');
            var listing = new OrganizationObservation(new(fields[0], "ligne 7", "official_record", null, []),
                fields[0], fields[1], "administrative_service", "public", null, [], [])
            {
                Presence = new(new("inventaire-civil", fields[0], true), OrganizationExtent.Whole,
                    [OrganizationSite.From(fields[2])!], OrganizationAddress.From(fields[3], fields[4], fields[5], fields[6]))
            };
            var replacement = await Publish("autre-format", 2, listing);
            await Confirmed(replacement);
            Assert.True(await projection.RebuildAsync("autre-format", default));
            await Confirmed(replacement);

            // A conflicting address revokes the link. Permission loss keeps the
            // candidate separate, even when the previous address is still in history.
            await Publish("autre-format", 3, listing with
            {
                Presence = listing.Presence with { Address = OrganizationAddress.From("99 rue des Marées", fields[4], fields[5], fields[6]) }
            });
            Assert.Equal(replacement, (await Get(replacement)).GetProperty("canonicalId").GetGuid());
            await Publish("autre-format", 4, listing with { Presence = listing.Presence with { Address = null } });
            var unconfirmed = await Get(replacement);
            Assert.Equal(replacement, unconfirmed.GetProperty("canonicalId").GetGuid());
            Assert.Equal("ambiguous", unconfirmed.GetProperty("state").GetString());
            var candidate = Assert.Single(unconfirmed.GetProperty("candidates").EnumerateArray());
            Assert.Equal(root, candidate.GetProperty("id").GetGuid());
            Assert.Equal(2, candidate.GetProperty("sources").GetArrayLength());
            Assert.Empty(unconfirmed.GetProperty("links").EnumerateArray());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate WHERE method = 'organization_presence' AND state = 'confirmed'
                """));
        });
}
