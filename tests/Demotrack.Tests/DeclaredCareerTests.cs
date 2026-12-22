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
    private const string Role = "Directrice technique";

    [PostgreSqlFact]
    public Task SuccessiveDeclarationsCorroborateOnlyTheSameCareerEpisodeUntilWithdrawal() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            foreach (var (source, isPrimary) in new[] { (OtherSource, false), (Authority, true) })
            {
                var snapshot = Filing(source, isPrimary, earlierExercise: source == Authority);
                var accepted = await store.AcceptAsync(snapshot, default);
                await new IdentityProjection(dataSource).ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
            }
            var (canonical, alias) = await db.QuerySingleAsync<(Guid, Guid)>("""
                SELECT canonical_id, alias_id FROM read_model.current_person_link
                """);
            Assert.NotEqual(canonical, alias);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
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

            var holder = await db.QuerySingleAsync<Guid>("""
                SELECT person_id FROM read_model.position WHERE source = @source AND external_id = 'exercise'
                """, new { source = Authority });
            var local = Assert.Single(await Items($"/api/persons/{holder}/career"),
                row => row.GetProperty("startDate").GetString() == "2019-01-01");
            Assert.Equal(holder, local.GetProperty("person").GetProperty("id").GetGuid());
            Assert.Equal(episode.GetProperty("factId").GetInt64(), local.GetProperty("factId").GetInt64());
            Assert.Equal(2, local.GetProperty("sources").GetArrayLength());

            await store.WithdrawAsync(sourceKey, "observation", "exercise", default);
            var remaining = await Items(chronology);
            Assert.Equal(2, remaining.Length);
            var independent = Assert.Single(remaining, row => row.GetProperty("effectiveFrom").GetString() == "2019-01-01");
            Assert.Equal(episode.GetProperty("evidenceId").GetInt64(), independent.GetProperty("evidenceId").GetInt64());
            Assert.False(HasFactId(independent));
            Assert.False(independent.TryGetProperty("factEvidence", out _));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" + reference)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/canonical/sources/" + declaration)).StatusCode);
        });

    [PostgreSqlFact]
    public Task RepeatedImpreciseActivitiesRequireCurrentIndependentEmployerIdentityProof() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            async Task PublishAsync(string source, bool isPrimary, int version, bool employerIdentifier)
            {
                var accepted = await store.AcceptAsync(Filing(source, isPrimary, earlierExercise: false, impreciseExercises: true,
                    version: version, employerIdentifier: employerIdentifier), default);
                await projection.ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
            }
            await PublishAsync(Authority, isPrimary: true, 1, employerIdentifier: true);
            await PublishAsync(OtherSource, isPrimary: false, 1, employerIdentifier: false);
            var canonical = await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.current_person_link");
            Assert.Equal(8, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            async Task<JsonElement[]> Items(string path) => (await http.GetFromJsonAsync<JsonElement>(path))
                .GetProperty("items").EnumerateArray().ToArray();
            Task<JsonElement[]> Chronology(Guid root) => Items($"/api/canonical/entities/{root}/chronology");
            Task<JsonElement[]> Career() => Items($"/api/persons/canonical:person:{canonical}/career");
            Task<JsonElement[]> Neighbors(Guid root) => Items($"/api/canonical/graph/{root}/neighbors");
            static JsonElement[] Titled(JsonElement[] items, string title) =>
                items.Where(row => row.GetProperty("title").GetString() == title).ToArray();

            async Task AssertSeparateAsync(string title, JsonElement[] chronology, JsonElement[] career, JsonElement[] edges)
            {
                var positions = Titled(chronology, title);
                Assert.Equal(2, positions.Length);
                Assert.All(positions, row =>
                {
                    Assert.False(HasFactId(row));
                    Assert.False(row.TryGetProperty("factEvidence", out _));
                });
                var roles = Titled(career, title);
                Assert.Equal(2, roles.Length);
                Assert.All(roles, row =>
                {
                    Assert.False(HasFactId(row));
                    Assert.Single(row.GetProperty("sources").EnumerateArray());
                    Assert.False(row.GetProperty("dateConflict").GetBoolean());
                });
                var organizations = roles.Select(row => row.GetProperty("organization").GetProperty("id").GetGuid()).ToArray();
                Assert.NotEqual(organizations[0], organizations[1]);
                Assert.Equal(roles[0].GetProperty("organization").GetProperty("name").GetString(),
                    roles[1].GetProperty("organization").GetProperty("name").GetString());
                foreach (var organization in organizations)
                {
                    var position = Assert.Single(Titled(await Chronology(organization), title));
                    Assert.False(HasFactId(position));
                    Assert.False(position.TryGetProperty("factEvidence", out _));
                }
                var separateEdges = edges.Where(edge => edge.GetProperty("summary").GetProperty("title").GetString() == title).ToArray();
                Assert.Equal(2, separateEdges.Length);
                foreach (var edge in separateEdges)
                {
                    Assert.False(HasFactId(edge));
                    var proof = await http.GetFromJsonAsync<JsonElement>(
                        $"/api/canonical/graph/edges/{edge.GetProperty("edgeId").GetInt64()}/evidence?rootId={canonical}");
                    Assert.Empty(proof.GetProperty("corroboratingProofs").EnumerateArray());
                }
            }

            await AssertSeparateAsync(Role, await Chronology(canonical), await Career(), await Neighbors(canonical));
            await PublishAsync(OtherSource, isPrimary: false, 2, employerIdentifier: true);
            var council = await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.regional_council_identity_link_evidence");
            Assert.Equal(canonical, await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.current_person_link"));

            var chronology = await Chronology(canonical);
            var career = await Career();
            Assert.Equal(7, chronology.Length);
            Assert.Equal(7, career.Length);
            var episode = Assert.Single(Titled(chronology, Role));
            var organizationEpisode = Assert.Single(Titled(await Chronology(council), Role));
            var factId = episode.GetProperty("factId").GetInt64();
            Assert.Equal(factId, organizationEpisode.GetProperty("factId").GetInt64());
            var sources = EpisodeReferences(episode);
            Assert.Equal(2, sources.Length);
            Assert.Equal(sources, EpisodeReferences(organizationEpisode));

            var role = Assert.Single(Titled(career, Role));
            Assert.Equal(factId, role.GetProperty("factId").GetInt64());
            Assert.False(role.GetProperty("dateConflict").GetBoolean());
            var proofs = role.GetProperty("sources").EnumerateArray().ToArray();
            Assert.Equal(2, proofs.Length);
            Assert.Equal(sources, proofs.Select(proof => proof.GetProperty("sourceReference").GetString()!).Order().ToArray());
            Assert.NotEqual(proofs[0].GetProperty("declarationReference").GetString(), proofs[1].GetProperty("declarationReference").GetString());
            Assert.All(proofs, proof =>
            {
                Assert.Equal("2024-09", proof.GetProperty("declaredStartDate").GetString());
                Assert.Equal("month", proof.GetProperty("declaredStartDatePrecision").GetString());
                Assert.Equal("09/2024", proof.GetProperty("declaredStartDateRaw").GetString());
                Assert.Equal("2024", proof.GetProperty("declaredEndDate").GetString());
                Assert.Equal("year", proof.GetProperty("declaredEndDatePrecision").GetString());
                Assert.Equal("2024", proof.GetProperty("declaredEndDateRaw").GetString());
                Assert.False(proof.GetProperty("declaredDateConflict").GetBoolean());
            });
            foreach (var proof in proofs)
            {
                var source = proof.GetProperty("dataset").GetString()!;
                var digest = Digest(source, source == Authority ? 1 : 2);
                await AssertPublishedProofAsync(http, proof.GetProperty("sourceReference").GetString(), digest, "/declaration/activities/1");
                await AssertPublishedProofAsync(http, proof.GetProperty("declarationReference").GetString(), digest, "/declaration");
            }

            var evidenceIds = new[] { episode.GetProperty("evidenceId").GetInt64(),
                Assert.Single(episode.GetProperty("factEvidence").EnumerateArray()).GetProperty("evidenceId").GetInt64() }.Order().ToArray();
            var edges = await Neighbors(canonical);
            foreach (var root in new[] { canonical, council })
            {
                var neighbors = root == canonical ? edges : await Neighbors(root);
                var episodeEdges = neighbors.Where(edge => edge.GetProperty("summary").GetProperty("title").GetString() == Role).ToArray();
                Assert.Equal(2, episodeEdges.Length);
                foreach (var edge in episodeEdges)
                {
                    Assert.Equal(factId, edge.GetProperty("factId").GetInt64());
                    Assert.Equal(canonical, edge.GetProperty("from").GetProperty("id").GetGuid());
                    Assert.Equal(council, edge.GetProperty("to").GetProperty("id").GetGuid());
                    var evidence = await http.GetFromJsonAsync<JsonElement>(
                        $"/api/canonical/graph/edges/{edge.GetProperty("edgeId").GetInt64()}/evidence?rootId={root}");
                    var support = Assert.Single(evidence.GetProperty("corroboratingProofs").EnumerateArray()).GetProperty("proof");
                    var primary = evidence.GetProperty("proof");
                    Assert.Equal(evidenceIds, new[] { primary.GetProperty("evidenceId").GetInt64(), support.GetProperty("evidenceId").GetInt64() }.Order().ToArray());
                }
            }

            foreach (var title in new[] { "Ingénieure", "Responsable", "Cheffe de projet" })
                await AssertSeparateAsync(title, chronology, career, edges);

            // A correction removes the identifier while retaining the holder and the activity.
            await PublishAsync(OtherSource, isPrimary: false, 3, employerIdentifier: false);
            Assert.True(await projection.RebuildAsync(OtherSource, default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.regional_council_identity_link_evidence"));
            Assert.Equal(canonical, await db.QuerySingleAsync<Guid>("SELECT canonical_id FROM read_model.current_person_link"));
            await AssertSeparateAsync(Role, await Chronology(canonical), await Career(), await Neighbors(canonical));
        });

    private static bool HasFactId(JsonElement row) => row.TryGetProperty("factId", out var fact) && fact.ValueKind != JsonValueKind.Null;

    private static string[] EpisodeReferences(JsonElement episode) => new[] { episode.GetProperty("sourceReference").GetString()! }
        .Concat(episode.GetProperty("factEvidence").EnumerateArray().Select(proof => proof.GetProperty("sourceReference").GetString()!))
        .Order().ToArray();

    private static string Digest(string source, int version = 1) => new(source == Authority ? 'a' : (char)('a' + version), 64);

    private static ObservationSnapshot Filing(string source, bool isPrimary, bool earlierExercise, bool impreciseExercises = false,
        int version = 1, bool employerIdentifier = true)
    {
        const string record = "88";
        const string person = Authority + ":person:" + record;
        const string employer = "employer";
        var filing = source + "-filing";
        var edition = version.ToString();
        var filedOn = new DateOnly(earlierExercise ? 2023 : 2025, 1, 15);
        ObservationEvidence Declared(string id, string locator) => new(id, locator, "declaration", filedOn, [], SourceRecordId: filing);
        PositionObservation Exercise(string id, int year, string locator) => new(Declared(id, locator), person, employer,
            Role, "professional", "unknown", new DateOnly(year, 1, 1), new DateOnly(year + 1, 12, 31),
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
                person, "Camille", "Exemple", OfficialId: new PersonRegistration(Authority, record, isPrimary)),
            new DeclarationObservation(Declared(filing, "/declaration"), person, filing, edition, "DI", filedOn.ToString("yyyy-MM-dd"), "day"),
            new OrganizationObservation(new(employer, "/declaration/activities/1/employer", "official_record", filedOn, []), employer,
                "Conseil régional d’Île-de-France", "regional_council", "public", null, [],
                employerIdentifier ? ["insee:region:11"] : [], RegistryAuthority: source == Authority)
            {
                IdentifierOrigin = employerIdentifier ? new(isPrimary ? "regional-register" : "council", employer, true) : null
            },
            activity
        ];
        if (earlierExercise)
            observations.Add(Exercise("earlier", 2017, "/declaration/activities/2"));
        if (impreciseExercises)
        {
            AddUnverifiedEmployer(2, "Ingénieure", "Atelier des Rivages", []);
            AddUnverifiedEmployer(3, "Responsable", "Atelier des Dunes", source == Authority ? ["siren:123456782"] : []);
            AddUnverifiedEmployer(4, "Cheffe de projet", "Atelier du Port", [source == Authority ? "siren:123456782" : "siren:987654324"]);

            void AddUnverifiedEmployer(int index, string title, string name, string[] identifiers)
            {
                var key = $"employer-{index}";
                var locator = $"/declaration/activities/{index}";
                observations.Add(new OrganizationObservation(Declared(key, locator + "/employer"), key,
                    name, "declared_organization", "private", null, [], identifiers));
                observations.Add(activity with
                {
                    Evidence = Declared($"exercise-{index}", locator),
                    OrganizationKey = key,
                    Title = title
                });
            }
        }
        var document = new ObservationDocument(filing, edition, source, "Déclarations", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, filedOn.AddDays(version - 1), Digest(source, version));
        return new(source, document, observations, observations.Count, 0, new Dictionary<string, int>());
    }
}
