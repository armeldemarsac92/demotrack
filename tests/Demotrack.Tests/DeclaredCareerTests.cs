using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DeclaredCareerTests
{
    private const string Authority = "registre-fictif";
    private const string OtherSource = "declarations-fictives";

    [PostgreSqlFact]
    public Task SuccessiveDeclarationsCorroborateOnlyTheSameCareerEpisodeUntilWithdrawal() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            foreach (var source in new[] { Authority, OtherSource })
            {
                var snapshot = Filing(source, earlierExercise: source == Authority);
                var accepted = await store.AcceptAsync(snapshot, default);
                await new IdentityProjection(dataSource).ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
            }
            var (canonical, alias) = await db.QuerySingleAsync<(Guid, Guid)>("""
                SELECT canonical_id, alias_id FROM read_model.current_person_link
                """);
            Assert.NotEqual(canonical, alias);
            Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var chronology = $"/api/canonical/entities/{canonical}/chronology";
            async Task<JsonElement[]> Items(string path) => (await http.GetFromJsonAsync<JsonElement>(path))
                .GetProperty("items").EnumerateArray().ToArray();
            var episodes = await Items(chronology);
            Assert.Equal(2, episodes.Length);
            var episode = Assert.Single(episodes, row => row.GetProperty("effectiveFrom").GetString() == "2019-01-01");
            var distinct = Assert.Single(episodes, row => row.GetProperty("effectiveFrom").GetString() == "2017-01-01");
            Assert.False(distinct.TryGetProperty("factEvidence", out _));
            var witness = Assert.Single(episode.GetProperty("factEvidence").EnumerateArray());
            Assert.Equal("2020-12-31", witness.GetProperty("effectiveTo").GetString());
            Assert.NotEqual(episode.GetProperty("source").GetString(), witness.GetProperty("source").GetString());
            var reference = witness.GetProperty("sourceReference").GetString();
            Assert.NotEqual(episode.GetProperty("sourceReference").GetString(), reference);
            var declaration = witness.GetProperty("declarationReference").GetString();
            Assert.NotEqual(episode.GetProperty("declarationReference").GetString(), declaration);
            var sourceKey = witness.GetProperty("source").GetString()!;
            Assert.Equal(sourceKey + "-filing", witness.GetProperty("declarationId").GetString());
            Assert.Equal("1", witness.GetProperty("declarationVersion").GetString());
            var digest = Digest(sourceKey);
            await AssertPublishedProofAsync(http, reference, digest, "/declaration/activities/1");
            await AssertPublishedProofAsync(http, declaration, digest, "/declaration");

            var career = await Items($"/api/persons/canonical:person:{canonical}/career");
            Assert.Equal(2, career.Length);
            var role = Assert.Single(career, row => row.GetProperty("startDate").GetString() == "2019-01-01");
            Assert.Equal(2, role.GetProperty("sources").GetArrayLength());

            await store.WithdrawAsync(sourceKey, "observation", "exercise", default);
            var remaining = await Items(chronology);
            Assert.Equal(2, remaining.Length);
            var independent = Assert.Single(remaining, row => row.GetProperty("effectiveFrom").GetString() == "2019-01-01");
            Assert.Equal(episode.GetProperty("evidenceId").GetInt64(), independent.GetProperty("evidenceId").GetInt64());
            Assert.False(independent.TryGetProperty("factEvidence", out _));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + reference)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/canonical/sources/" + declaration)).StatusCode);
        });

    [PostgreSqlFact]
    public Task RepeatedImpreciseActivitiesCorroborateUnlessEmployerIdentifiersDisagree() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            foreach (var source in new[] { Authority, OtherSource })
            {
                var accepted = await store.AcceptAsync(Filing(source, earlierExercise: false, impreciseExercises: true), default);
                await new IdentityProjection(dataSource).ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
            }
            var canonical = await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.current_person_link");
            Assert.Equal(4, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var career = (await http.GetFromJsonAsync<JsonElement>($"/api/persons/canonical:person:{canonical}/career"))
                .GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(3, career.Length);
            var role = Assert.Single(career, row => row.GetProperty("title").GetString() == "Directrice technique");
            Assert.False(role.GetProperty("dateConflict").GetBoolean());
            var proofs = role.GetProperty("sources").EnumerateArray().ToArray();
            Assert.Equal(2, proofs.Length);
            Assert.NotEqual(proofs[0].GetProperty("declarationReference").GetString(), proofs[1].GetProperty("declarationReference").GetString());
            Assert.All(proofs, proof =>
            {
                Assert.Equal("2024-09", proof.GetProperty("declaredStartDate").GetString());
                Assert.Equal("month", proof.GetProperty("declaredStartDatePrecision").GetString());
                Assert.Equal("2024", proof.GetProperty("declaredEndDate").GetString());
                Assert.Equal("year", proof.GetProperty("declaredEndDatePrecision").GetString());
                Assert.False(proof.GetProperty("declaredDateConflict").GetBoolean());
            });

            var separate = career.Where(row => row.GetProperty("title").GetString() == "Cheffe de projet").ToArray();
            Assert.Equal(2, separate.Length);
            Assert.All(separate, row =>
            {
                Assert.Equal("Atelier du Port", row.GetProperty("organization").GetProperty("name").GetString());
                Assert.Single(row.GetProperty("sources").EnumerateArray());
                Assert.False(row.GetProperty("dateConflict").GetBoolean());
            });
            Assert.NotEqual(separate[0].GetProperty("organization").GetProperty("id").GetGuid(),
                separate[1].GetProperty("organization").GetProperty("id").GetGuid());
        });

    private static string Digest(string source) => new(source == Authority ? 'a' : 'b', 64);

    private static ObservationSnapshot Filing(string source, bool earlierExercise, bool impreciseExercises = false)
    {
        const string record = "88";
        const string person = Authority + ":person:" + record;
        const string employer = "employer";
        var filing = source + "-filing";
        var filedOn = new DateOnly(earlierExercise ? 2023 : 2025, 1, 15);
        ObservationEvidence Declared(string id, string locator) => new(id, locator, "declaration", filedOn, [], SourceRecordId: filing);
        PositionObservation Exercise(string id, int year, string locator) => new(Declared(id, locator), person, employer,
            "Directrice technique", "professional", "unknown", new DateOnly(year, 1, 1), new DateOnly(year + 1, 12, 31),
            EffectiveFromPrecision: "day", EffectiveToPrecision: "day");
        var activity = Exercise("exercise", 2019, "/declaration/activities/1");
        if (impreciseExercises)
            activity = activity with
            {
                EffectiveFrom = new DateOnly(2024, 9, 1),
                EffectiveFromPrecision = "month",
                EffectiveFromRaw = "09/2024",
                EffectiveTo = new DateOnly(2024, 1, 1),
                EffectiveToPrecision = "year",
                EffectiveToRaw = "2024"
            };
        List<Observation> observations =
        [
            new PersonObservation(new(record, "/person", "official_record", filedOn, [], SourceRecordId: record),
                person, "Camille", "Exemple", IdentifierAuthority: Authority),
            new DeclarationObservation(Declared(filing, "/declaration"), person, filing, "1", "DI", filedOn.ToString("yyyy-MM-dd"), "day"),
            new OrganizationObservation(Declared(employer, "/declaration/activities/1/employer"), employer,
                "Atelier des Rivages", "declared_organization", "private", null, [], []),
            activity
        ];
        if (earlierExercise)
            observations.Add(Exercise("earlier", 2017, "/declaration/activities/2"));
        if (impreciseExercises)
        {
            const string otherEmployer = "other-employer";
            observations.Add(new OrganizationObservation(Declared(otherEmployer, "/declaration/activities/2/employer"), otherEmployer,
                "Atelier du Port", "declared_organization", "private", null, [],
                [source == Authority ? "siren:123456782" : "siren:987654324"]));
            observations.Add(activity with
            {
                Evidence = Declared("other-exercise", "/declaration/activities/2"),
                OrganizationKey = otherEmployer,
                Title = "Cheffe de projet"
            });
        }
        var document = new ObservationDocument(filing, "1", source, "Déclarations", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, filedOn, Digest(source));
        return new(source, document, observations, observations.Count, 0, new Dictionary<string, int>());
    }
}
