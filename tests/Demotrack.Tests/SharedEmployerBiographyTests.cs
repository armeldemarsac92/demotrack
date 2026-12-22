using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class BiographyNoticesTests
{
    [PostgreSqlFact]
    public Task UnEmploiBiographiqueExigeLesPiecesDeSonEpisode() => WithDatabase(async (database, db) =>
    {
        const string siren = "123456782";
        var act = Document("act", "https://example.test/act") with { Sha256 = new string('b', 64) };
        var deposit = Document("depot",
            "https://journal-officiel-datadila.opendatasoft.com/api/explore/v2.0/catalog/datasets/jo_associations/records/depot")
            with
        { Sha256 = new string('c', 64) };
        var proof = new BiographyOrganizationAttestation(siren, [
            new(act, "Page 1", "official-act")
            { Support = new("act-fixture", OrganizationSupportKind.EpisodeOrganization) },
            new(deposit, "$.fields.dca_siren", "administrative")
            { Support = new("comptes-associations", OrganizationSupportKind.Identifier, siren) }
        ]);
        BiographyProfile Notice(string id, string name, char hash)
        {
            var profile = Profile(id, Url + "/" + id);
            return profile with
            {
                GivenName = name,
                Document = profile.Document with { Sha256 = new string(hash, 64) },
                Positions = [
                    new("office", "service", "Direction fictive", "Service", "Direction", "public", "2020", "2023", "Titre"),
                    profile.Positions[0] with { Kind = "professional", OrganizationAttestation = proof },
                profile.Positions[0] with
                {
                    Id = "presidence", Kind = "professional", Title = "Présidence", StartsAt = "2024", EndsAt = "2025",
                    Locator = "Paragraphe 2",
                    OrganizationAttestation = proof with { Sources = [proof.Sources[0] with { Locator = "Page 2" }, proof.Sources[1]] }
                }
                ]
            };
        }

        var projection = new IdentityProjection(database);
        var people = await BiographyManifest.AcceptAsync(database,
            new([Notice("a", "Camille", 'a'), Notice("b", "Sacha", 'd')], 2), Acquired, default);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(people.BatchId!.Value, BiographyConnector.Source, people.Revision), default);
        var store = new SnapshotStore(database);
        var unit = new OrganizationObservation(new("unit", "ligne 1", "official_record", null, []), "unit", "Atelier",
            "legal_unit", "private", null, [], ["siren:" + siren], SirenEvidence: SirenEvidence.Register)
        { IdentifierOrigin = new("registre", siren, true) };
        var record = await store.AcceptAsync(new("registre", new("register", "1", "Registre", "Fiche",
            "https://example.test/unit", "Test", Acquired, null, new string('e', 64)), [unit], 1, 0,
            new Dictionary<string, int>())
        { RegisterCheck = new(siren, "checked", "5710", AdministrativeState: "A") }, default, scope: siren);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(record.BatchId!.Value, "registre", record.Revision), default);

        await using var app = await StartApiAsync(database);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        async Task<JsonElement[]> Read() => (await http.GetFromJsonAsync<JsonElement>("/api/canonical/shared-employers"))
            .GetProperty("items").EnumerateArray().ToArray();
        var group = Assert.Single(await Read());
        Assert.Equal(2, group.GetProperty("personCount").GetInt32());
        var positions = group.GetProperty("positions").EnumerateArray().ToArray();
        Assert.Equal(4, positions.Length);
        foreach (var job in positions)
        {
            var pieces = job.GetProperty("corroboration").EnumerateArray().Select(p => p.GetProperty("documentUrl").GetString()).ToArray();
            var actProof = Assert.Single(job.GetProperty("corroboration").EnumerateArray(),
                piece => piece.GetProperty("documentUrl").GetString() == act.Url);
            var second = job.GetProperty("position").GetProperty("title").GetString() == "Présidence";
            Assert.Equal(second ? "Page 2" : "Page 1", actProof.GetProperty("locator").GetString());
            Assert.Contains(deposit.Url, pieces);
        }

        await store.WithdrawAsync("act-fixture", "document", act.ExternalId, default);
        Assert.Empty(await Read());
        Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE position_kind = 'professional'"));
    });
}
