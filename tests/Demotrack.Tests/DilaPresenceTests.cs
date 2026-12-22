using System.IO.Compression;
using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class DilaPresenceTests
{
    private const string OfficeId = "00000000-0000-0000-0000-000000000001";
    private const string ParentId = "00000000-0000-0000-0000-000000000002";
    private const string Street = "12 rue Exemple";
    private const string PostalCode = "75001";
    private const string City = "Paris";

    [Fact]
    public async Task MapsDirectPublicInstitutionWithAllDistinctWebsitesAndAddressFingerprint()
    {
        var office = Service(OfficeId);
        office["site_internet"] = JsonNode.Parse("""
            [{"valeur":"https://office.example/"},{"valeur":"https://office.example/"},
             {"valeur":"https://second.example/office"},
             {"valeur":"https://third.example/office?lang=fr"},
             {"valeur":"https://lannuaire.service-public.gouv.fr/record"},
             {"valeur":"mailto:office@example.invalid"}]
            """);
        var mapped = await Map(office);
        var organization = Assert.Single(mapped.Observations.OfType<OrganizationObservation>());
        var presence = Assert.IsType<OrganizationPresence>(organization.Presence);
        Assert.Equal(OrganizationExtent.Whole, presence.Extent);
        Assert.Equal(new AttestationOrigin("dila:annuaire", "dila:org:" + OfficeId, true), presence.Origin);
        Assert.Equal([new OrganizationSite("office.example", true), new OrganizationSite("second.example", false),
            new OrganizationSite("third.example", false)], presence.Websites);
        Assert.DoesNotContain("lang=fr", presence.ToString());
        Assert.Equal("https://office.example/", organization.Website);
        Assert.Equal(OrganizationAddress.From(Street, PostalCode, City, "FR"), presence.Address);
        Assert.DoesNotContain(Street, organization.ToString());
        Assert.StartsWith(DilaObservations.MappingVersion, mapped.Document.Version);
    }

    [Theory]
    [InlineData("statut_de_diffusion", "false")]
    [InlineData("version_type", "Brouillon")]
    [InlineData("type_repertoire", "Répertoire")]
    public async Task RequiresPublicNonDirectoryRecord(string field, string value)
    {
        var office = Service(OfficeId);
        office[field] = value;
        Assert.Null(Assert.Single((await Map(office)).Observations.OfType<OrganizationObservation>()).Presence);
    }

    [Fact]
    public async Task ScopeFollowsStructuredTypeAndRealHierarchy()
    {
        var office = Service(OfficeId);
        var parent = Service(ParentId);
        parent["hierarchie"] = new JsonArray(new JsonObject { ["type_hierarchie"] = "Service Fils", ["service"] = OfficeId });
        Assert.Equal(OrganizationExtent.Subdivision, await Extent(office, parent));
        parent["type_repertoire"] = "Répertoire";
        Assert.Equal(OrganizationExtent.Whole, await Extent(office, parent));
        office["siret"] = "73282932000074";
        Assert.Equal(OrganizationExtent.Subdivision, await Extent(office));
        office["siren"] = "552100554";
        Assert.NotEqual(OrganizationExtent.Whole, await Extent(office));
        office.Remove("siren");
        office.Remove("siret");
        office["type_organisme"] = "Administration centrale (ou Ministère)";
        Assert.Equal(OrganizationExtent.Unspecified, await Extent(office));
    }

    [Theory]
    [InlineData("type_adresse", "Adresse postale")]
    [InlineData("pays", "")]
    [InlineData("nom_commune", "")]
    [InlineData("numero_voie", "Rue du 8 Mai")]
    [InlineData("complement1", "Bâtiment B")]
    [InlineData("service_distribution", "BP 42")]
    [InlineData("code_postal", "7500")]
    public async Task IncompleteOrAmbiguousPhysicalAddressAbstains(string field, string value)
    {
        var office = Service(OfficeId);
        office["adresse"]![0]![field] = value;
        Assert.Null(await Address(office));
    }

    [Fact]
    public async Task RepeatedPhysicalAddressIsValidButDifferentSitesAbstain()
    {
        var office = Service(OfficeId);
        var addresses = office["adresse"]!.AsArray();
        addresses.Add(PhysicalAddress());
        var postal = PhysicalAddress();
        postal["type_adresse"] = "Adresse postale";
        postal["numero_voie"] = "BP 42";
        addresses.Add(postal);
        Assert.NotNull(await Address(office));
        addresses[1]!["numero_voie"] = "17 rue Exemple";
        Assert.Null(await Address(office));
    }

    [PostgreSqlTest.PostgreSqlFact]
    public Task RelectureDuMemeAnnuaireConserveLaDateDeReferenceEtRefuseUnAncienLecteur() =>
        PostgreSqlTest.WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var current = (await Map(Service(OfficeId))) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["organization"] = 1 }
            };
            var updated = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
            var old = current with
            {
                Document = current.Document with { Version = "rules:2:annuaire.json", ProviderUpdatedAt = updated }
            };

            Assert.Equal("accepted", (await store.AcceptAsync(old, default)).Outcome);
            Assert.Equal("accepted", (await store.AcceptAsync(current, default)).Outcome);
            Assert.Equal("unchanged", (await store.AcceptAsync(old, default)).Outcome);
            Assert.Equal(updated.UtcDateTime, await db.ExecuteScalarAsync<DateTime>("""
                SELECT d.provider_updated_at FROM ingestion.document d
                JOIN ingestion.batch b ON b.document_id = d.id WHERE b.revision = 2
                """));

            var obsolete = old with
            {
                Document = old.Document with { Sha256 = new string('b', 64), ProviderUpdatedAt = updated.AddHours(1) }
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(obsolete, default));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
        });

    [Fact]
    public Task LeLienDePreuveInitialSurvitAuRemappageDuMemeFichierJusquAuRetrait() =>
        PostgreSqlTest.WithDatabase(async (dataSource, _) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var current = (await Map(Service(OfficeId))) with
            {
                MinimumCoverage = new Dictionary<string, int> { ["organization"] = 1 }
            };

            async Task<long> PublishAsync(ObservationSnapshot snapshot)
            {
                var accepted = await store.AcceptAsync(snapshot, default);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(
                    accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
                return accepted.Revision;
            }

            var first = await PublishAsync(current with
            {
                Document = current.Document with { Version = "rules:2:annuaire.json" }
            });
            var key = Assert.Single(current.Observations.OfType<OrganizationObservation>()).Evidence.ExternalId;
            var url = "/api/canonical/sources/" + CanonicalReads.Reference("organization", current.Source, first, key);
            await using var app = await PostgreSqlTest.StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var original = await http.GetStringAsync(url);
            Assert.Contains("rules:2:annuaire.json", original);

            Assert.True(await PublishAsync(current) > first);
            Assert.Equal(original, await http.GetStringAsync(url));

            await store.WithdrawAsync(current.Source, "observation", key, default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url)).StatusCode);
        });

    private static async Task<OrganizationExtent> Extent(params JsonObject[] services) =>
        (await Map(services)).Observations.OfType<OrganizationObservation>()
            .Single(organization => organization.SourceEntityId == "dila:org:" + OfficeId).Presence!.Extent;

    private static async Task<OrganizationAddress?> Address(JsonObject office) =>
        Assert.Single((await Map(office)).Observations.OfType<OrganizationObservation>()).Presence!.Address;

    private static JsonObject Service(string id) => new()
    {
        ["id"] = id,
        ["nom"] = "Établissement exemple",
        ["type_organisme"] = "Établissement public",
        ["statut_de_diffusion"] = "true",
        ["version_type"] = "Publiable",
        ["url_service_public"] = "https://lannuaire.service-public.gouv.fr/record",
        ["site_internet"] = new JsonArray(),
        ["ancien_nom"] = new JsonArray(),
        ["affectation_personne"] = new JsonArray(),
        ["hierarchie"] = new JsonArray(),
        ["adresse"] = new JsonArray(PhysicalAddress())
    };

    private static JsonObject PhysicalAddress() => new()
    {
        ["type_adresse"] = "Adresse",
        ["numero_voie"] = Street,
        ["code_postal"] = PostalCode,
        ["nom_commune"] = City,
        ["pays"] = "France"
    };

    private static async Task<ObservationSnapshot> Map(params JsonObject[] services)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("dila_refOrga_admin_Etat_fr_20261220.json").Open()))
            writer.Write(new JsonObject { ["service"] = new JsonArray(services.Select(s => s.DeepClone()).ToArray()) }.ToJsonString());
        using var factory = new Factory(buffer.ToArray());
        return DilaObservations.Map(await new DilaConnector(factory, TimeProvider.System).ReadAsync(default));
    }

    private sealed class Factory(byte[] archive) : IHttpClientFactory, IDisposable
    {
        private readonly Handler handler = new(archive);
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        public void Dispose() => handler.Dispose();
    }

    private sealed class Handler(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) });
    }
}
