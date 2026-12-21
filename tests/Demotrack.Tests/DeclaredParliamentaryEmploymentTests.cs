using System.Net;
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

public sealed class DeclaredParliamentaryEmploymentTests
{
    private const string GivenName = "Alix";
    private const string FamilyName = "Sureau-Exemple";
    private const string DeputyId = "PA9999991";
    private const string DeputyMandateKey = "assemblee:position:PM999991:PO999991";
    private const string SenatorId = "999999";
    private const string SenatorMandateKey = "senat:position:elusen:999991:senat";
    private const string EditionTime = "2026-03-03T08:00:00Z";
    private static readonly DateOnly MandateStart = new(2024, 7, 8);

    [PostgreSqlFact]
    public Task RapprocheUnEmploiDateEtRetireLeLienEnCasDHomonymieOuDeRetraitDuMandat() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);

            async Task PublishAsync(ObservationSnapshot edition, string scope = "")
            {
                var accepted = await store.AcceptAsync(edition with { MinimumCoverage = new Dictionary<string, int>() }, default, scope: scope);
                Assert.Equal("accepted", accepted.Outcome);
                await projection.ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, edition.Source, accepted.Revision), default);
            }

            Task<IEnumerable<(string Chamber, string Mandate, string StartPrecision, string EndPrecision)>> ReadEmploymentAsync() =>
                db.QueryAsync<(string, string, string, string)>("""
                    SELECT employment.chamber, mandate.external_id, employment.started_precision, employment.ended_precision
                    FROM read_model.declared_parliamentary_employment employment
                    JOIN ingestion.observation mandate ON mandate.id = employment.employer_position_observation_id
                    """);

            await PublishAsync(Declaration());
            Assert.Empty(await ReadEmploymentAsync());

            await PublishAsync(Assembly());
            Assert.Equal(("assemblee", $"{DeputyMandateKey}:{DeputyId}", "day", "day"), Assert.Single(await ReadEmploymentAsync()));

            var (employee, employer) = await db.QuerySingleAsync<(Guid, Guid)>("""
                SELECT person_id, employer_person_id FROM read_model.declared_parliamentary_employment
                """);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var chronologyUrl = $"/api/canonical/entities/{employee}/chronology";
            var careerUrl = $"/api/persons/{employee}/career";
            async Task<JsonElement[]> Items(string path) => (await http.GetFromJsonAsync<JsonElement>(path))
                .GetProperty("items").EnumerateArray().ToArray();

            var chronology = await Items(chronologyUrl);
            Assert.Equal(2, chronology.Length);
            var employment = Assert.Single(chronology, row => row.TryGetProperty("parliamentaryEmployer", out _));
            Assert.Equal("2024-09-01", employment.GetProperty("effectiveFrom").GetString());
            var verified = employment.GetProperty("parliamentaryEmployer");
            Assert.Equal(employer, verified.GetProperty("id").GetGuid());
            Assert.Equal($"{GivenName} {FamilyName}", verified.GetProperty("name").GetString());
            var actor = verified.GetProperty("actor");
            var mandate = verified.GetProperty("mandate");
            Assert.Equal("Député", mandate.GetProperty("title").GetString());
            Assert.Equal("2024-07-08", mandate.GetProperty("effectiveFrom").GetString());
            var actorReference = actor.GetProperty("sourceReference").GetString();
            var mandateReference = mandate.GetProperty("sourceReference").GetString();
            await AssertPublishedProofAsync(http, actorReference, new string('b', 64),
                $"json/acteur/{DeputyId}.json#$.acteur.etatCivil.ident");
            await AssertPublishedProofAsync(http, mandateReference, new string('b', 64),
                $"json/acteur/{DeputyId}.json#$.acteur.mandats.mandat[0]");
            var career = await Items(careerUrl);
            var role = Assert.Single(career, row => row.GetProperty("employer").ValueKind == JsonValueKind.Object);
            Assert.Equal(employer, role.GetProperty("employer").GetProperty("id").GetGuid());
            Assert.Equal("person", role.GetProperty("employer").GetProperty("kind").GetString());
            Assert.Contains(role.GetProperty("sources").EnumerateArray(), proof => proof.GetProperty("sourceReference").GetString() == actorReference);
            Assert.Contains(role.GetProperty("sources").EnumerateArray(), proof => proof.GetProperty("sourceReference").GetString() == mandateReference);

            // A scoped reading does not replace the export that supports this employment.
            await PublishAsync(Declaration() with { Observations = [], ReviewOnly = true }, "reading:independent-field");
            Assert.Single(await ReadEmploymentAsync());

            await PublishAsync(Senate());
            Assert.Empty(await ReadEmploymentAsync());
            Assert.All(await Items(chronologyUrl), row => Assert.False(row.TryGetProperty("parliamentaryEmployer", out _)));
            Assert.All(await Items(careerUrl), row => Assert.Equal(JsonValueKind.Null, row.GetProperty("employer").ValueKind));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + actorReference)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + mandateReference)).StatusCode);

            await store.WithdrawAsync(AssembleeConnector.Source, "observation", DeputyMandateKey, default);
            Assert.Equal(("senat", $"{SenatorMandateKey}:{SenatorId}", "day", "day"), Assert.Single(await ReadEmploymentAsync()));

            await store.WithdrawAsync(SenatConnector.Source, "observation", SenatorMandateKey, default);
            Assert.Empty(await ReadEmploymentAsync());
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE source = 'hatvp'"));
        });

    private static ObservationSnapshot Declaration()
    {
        const string locator = "/declarations/declaration[1]";
        var september = new DateTime(2024, 9, 1);
        var october = new DateTime(2024, 10, 1);
        var year = new HatvpDate("2024", "2024", "year", new DateTime(2024, 1, 1), new DateTime(2025, 1, 1).AddTicks(-1));
        HatvpField Field(string value, string name) => new(value, $"{locator}/{name}");
        HatvpActivity Employment(int index, HatvpDate start, HatvpDate end)
        {
            var row = $"{locator}/activProfCinqDerniereDto/items[1]/items[{index}]";
            return new HatvpActivity("professional", new("Collaboratrice parlementaire", row + "/description"),
                new($"{GivenName} {FamilyName}", row + "/employeur"), start, end, null, row);
        }

        var declaration = new HatvpDeclaration(Field("00000000-0000-4000-8000-000000000001", "uuid"), Field("1", "declarationVersion"),
            Field("DI", "general/typeDeclaration/id"), null, null,
            Field("Lou", "general/declarant/prenom"), Field("Témoin-Exemple", "general/declarant/nom"),
            null, null, null, null, null, null, null, null, null, locator,
            [Employment(1, new("01/09/2024", "2024-09-01", "day", september, september),
                new("01/10/2024", "2024-10-01", "day", october, october)), Employment(2, year, year)]);
        var document = Document(HatvpConnector.Source, HatvpConnector.ExportUrl, "declarations.xml", 'a');
        return HatvpObservations.BuildSnapshot(new HatvpSnapshot(document, null, [declaration], 1, 0, 0, 0), default);
    }

    internal static ObservationSnapshot Assembly()
    {
        const string actorPath = "json/acteur/" + DeputyId + ".json#$.acteur";
        var actor = new AssembleeActor(DeputyId, GivenName, FamilyName, actorPath + ".etatCivil.ident", null, null);
        var chamber = new AssembleeBody("PO999991", "Assemblée nationale", "ASSEMBLEE", "json/organe/PO999991.json#$.organe");
        var mandate = new AssembleeMandate("PM999991", DeputyId, chamber.ExternalId, chamber.Type, "Député", MandateStart,
            null, null, actorPath + ".mandats.mandat[0]");
        var document = Document(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "amo.json.zip", 'b');
        return AssembleeObservations.Map(new AssembleeSnapshot(document, [actor], [chamber], [mandate], [], 1, 0, 0, EditionTime));
    }

    private static ObservationSnapshot Senate()
    {
        const string filename = SenatConnector.SenatorsFile;
        var actor = new SenatActor(SenatorId, GivenName, FamilyName, $"{filename}#L10 (sen:{SenatorId})", null, null);
        var chamber = new SenatBody("senat", "Sénat", "SENAT", filename + "#elusen");
        var mandate = new SenatMandate("elusen:999991", SenatorId, chamber.ExternalId, chamber.Type, "Sénateur", MandateStart,
            null, null, "ACTIF", filename + "#L20 (elusen:999991)");
        var document = Document(SenatConnector.Source, SenatConnector.ExportUrl, filename, 'c');
        return SenatObservations.Map(new SenatSnapshot(document, [actor], [chamber], [mandate], [], 1, 0, 0));
    }

    private static SourceDocument Document(string source, string url, string filename, char digest) =>
        new(source + "-emploi-exemple", source, "Qualification", source + "-emploi-exemple", url, "Qualification", EditionTime,
            EditionTime, filename, "Licence ouverte", new string(digest, 64));
}
