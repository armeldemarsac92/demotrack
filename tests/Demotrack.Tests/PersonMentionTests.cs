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

public sealed class PersonMentionTests
{
    [PostgreSqlFact]
    public Task IndependentPublishersReleaseOnlyMentionsWithTheirOwnPublicEmploymentProof() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            const string name = "Camille Exemple";
            var csv = "staff-17;Camille;Exemple;job-28;member-43;seat-50;chamber-11".Split(';');
            using var renamed = JsonDocument.Parse("""
                {"card":"worker-93","firstName":"Camille","lastName":"Exemple","employment":"contract-5",
                 "officeHolder":"elected-72","office":"term-61","institution":"house-2"}
                """);
            var json = new[] { "card", "firstName", "lastName", "employment", "officeHolder", "office", "institution" }
                .Select(field => renamed.RootElement.GetProperty(field).GetString()!).ToArray();
            var first = Map("staff-list", csv, "row 17", 'a');
            var second = Map("chamber-feed", json, "$.card", 'b');

            // The same names cannot compensate for a missing position, a position
            // belonging to somebody else, or a mandate held by another employer.
            first = first with
            {
                Observations = [.. first.Observations,
                    new PersonObservation(Evidence("missing", "row 18"), "worker-missing", csv[1], csv[2],
                        MentionPositionKey: "absent-job"),
                    new PersonObservation(Evidence("other-position", "row 19"), "worker-other", csv[1], csv[2],
                        MentionPositionKey: csv[3]),
                    new PersonObservation(Evidence("other-member", "member 44"), "member-44", "Lou", "Autre",
                        OfficialId: new PersonRegistration("membership-register", "B-44", true)),
                    new PersonObservation(Evidence("wrong-employer", "row 20"), "worker-wrong", csv[1], csv[2],
                        MentionPositionKey: "job-29"),
                    new PositionObservation(Evidence("job-29", "row 20"), "worker-wrong", csv[6],
                        "Collaboration parlementaire", "parliamentary_collaboration", "unknown",
                        EmployerPersonKey: "member-44", EmployerPositionKey: csv[5])]
            };

            var firstRevision = await Publish(first);
            var secondRevision = await Publish(second);
            var firstId = await PersonId(first.Source, csv[0]);
            var secondId = await PersonId(second.Source, json[0]);
            var employer = await PersonId(first.Source, csv[4]);
            Assert.Equal((employer, csv[5]), await db.QuerySingleAsync<(Guid, string)>("""
                SELECT role.employer_person_id, mandate.external_id
                FROM ingestion.public_parliamentary_collaboration role
                JOIN ingestion.observation mandate ON mandate.id = role.employer_position_observation_id
                WHERE role.person_id = @firstId
                """, new { firstId }));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            await AssertVisible(firstId, secondId);
            var firstProof = await AssertPerson(first, csv[0], firstId, firstRevision);
            await AssertPerson(second, json[0], secondId, secondRevision);
            foreach (var key in new[] { "missing", "other-position", "wrong-employer" })
                await AssertUnavailable("/api/canonical/sources/" + CanonicalReads.Reference("person", first.Source, firstRevision, key));

            var audit = new IdentityCandidateAudit(dataSource);
            await audit.AuditAsync(default);
            Assert.Equal(new[] { (firstId, secondId), (secondId, firstId) }.OrderBy(pair => pair.Item1), await Candidates());
            Assert.Empty(await db.QueryAsync<Guid>("""
                SELECT alias_id FROM read_model.current_person_link WHERE alias_id IN (@firstId, @secondId)
                    OR canonical_id IN (@firstId, @secondId)
                """, new { firstId, secondId }));

            await store.WithdrawAsync(first.Source, "observation", csv[5], default);
            await AssertVisible(secondId);
            await AssertUnavailable($"/api/canonical/entities/{firstId}");
            await AssertUnavailable(firstProof);
            Assert.Equal(employer, await db.QuerySingleAsync<Guid>("""
                SELECT entity_id FROM read_model.published_identity WHERE entity_id = @employer
                """, new { employer }));
            Assert.True(await projection.RebuildAsync(first.Source, default));
            Assert.True(await projection.RebuildAsync(second.Source, default));
            await AssertVisible(secondId);
            await AssertUnavailable(firstProof);
            await AssertPerson(second, json[0], secondId, secondRevision);
            await audit.AuditAsync(default);
            Assert.Empty(await Candidates());

            async Task<long> Publish(ObservationSnapshot snapshot)
            {
                var accepted = await store.AcceptAsync(snapshot with { Received = snapshot.Observations.Count }, default);
                Assert.Equal("accepted", accepted.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value,
                    snapshot.Source, accepted.Revision), default);
                return accepted.Revision;
            }

            Task<Guid> PersonId(string source, string key) => db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @source AND source_entity_id = @key AND kind = 'person'
                """, new { source, key });

            async Task AssertVisible(params Guid[] ids)
            {
                Assert.Equal(ids.Order(), (await db.QueryAsync<Guid>("""
                    SELECT entity_id FROM read_model.published_identity WHERE kind = 'person' AND display_name = @name
                    """, new { name })).Order());
                var entities = await http.GetFromJsonAsync<JsonElement>("/api/canonical/entities?kind=person");
                var mentions = entities.GetProperty("items").EnumerateArray()
                    .Where(item => item.GetProperty("name").GetString() == name).ToArray();
                Assert.Equal(ids.Order(), mentions.Select(item => item.GetProperty("id").GetGuid()).Order());
                Assert.All(mentions, item => Assert.Equal("provisional", item.GetProperty("identityState").GetString()));
                var directory = await http.GetFromJsonAsync<JsonElement>("/api/canonical/directory?kind=person");
                Assert.Equal(ids.Order(), directory.GetProperty("items").EnumerateArray()
                    .Where(item => item.GetProperty("name").GetString() == name)
                    .Select(item => item.GetProperty("id").GetGuid()).Order());
            }

            async Task<string> AssertPerson(ObservationSnapshot snapshot, string key, Guid id, long revision)
            {
                var profile = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}");
                Assert.Equal("person", profile.GetProperty("kind").GetString());
                Assert.Equal("provisional", profile.GetProperty("identityState").GetString());
                Assert.Equal(key, profile.GetProperty("sourceId").GetString());
                var mention = snapshot.Observations.OfType<PersonObservation>().Single(person => person.SourceEntityId == key);
                var reference = profile.GetProperty("sourceReference").GetString();
                Assert.Equal(CanonicalReads.Reference("person", snapshot.Source, revision, mention.Evidence.ExternalId), reference);
                await AssertPublishedProofAsync(http, reference, snapshot.Document.Sha256, mention.Evidence.Locator);
                return "/api/canonical/sources/" + reference;
            }

            async Task AssertUnavailable(string path)
            {
                using var response = await http.GetAsync(path);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            async Task<IEnumerable<(Guid, Guid)>> Candidates() => (await db.QueryAsync<(Guid, Guid)>("""
                SELECT r.entity_id, (candidate->>'MemberId')::uuid
                FROM knowledge.identity_candidate_review r
                JOIN read_model.projected_identity p ON p.entity_id = r.entity_id
                CROSS JOIN LATERAL jsonb_array_elements(r.candidates) candidate
                WHERE p.kind = 'person' AND p.display_name = @name AND r.outcome = 'candidate'
                """, new { name })).OrderBy(pair => pair.Item1);
        });

    [PostgreSqlFact]
    public Task DependentNamesAndOnlyTheirOwnJobsFollowTheMandate() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            async Task Publish(ObservationSnapshot input)
            {
                var accepted = await store.AcceptAsync(input with { Received = input.Observations.Count }, default);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value,
                    input.Source, accepted.Revision), default);
            }

            var roster = Map("roster", ["staff", "Camille", "Exemple", "job", "deputy", "seat", "house"], "line 1", 'a');
            var worker = (PersonObservation)roster.Observations[0];
            var role = (PositionObservation)roster.Observations.Last();
            await Publish(roster with
            {
                Observations = [worker with { OfficialId = new("directory", "123", false) },
                    .. roster.Observations.Skip(1), role with { Evidence = Evidence("unrelated", "line 2") }]
            });
            var other = Map("directory", ["w", "Jess", "Autre", "j", "d", "s", "h"], "line 3", 'b');
            await Publish(other with
            {
                Observations = [
                    new PersonObservation(Evidence("entry", "line 4"), "direct", "Camille", "Exemple",
                        OfficialId: new("directory", "123", true)),
                    .. other.Observations.Select(o => o is PersonObservation { SourceEntityId: "d" } employer
                        ? employer with { MentionPositionKey = "missing" } : o)]
            });

            async Task<(int Links, int Jobs, int Hires)> Counts() =>
                await db.QuerySingleAsync<(int, int, int)>("""
                    SELECT (SELECT count(*)::int FROM read_model.identified_person_link),
                           (SELECT count(*)::int FROM read_model.position WHERE position_kind = 'parliamentary_collaboration'),
                           (SELECT count(*)::int FROM ingestion.public_parliamentary_collaboration)
                    """);

            Assert.Equal((1, 1, 1), await Counts());
            await store.WithdrawAsync(roster.Source, "observation", "seat", default);
            Assert.Equal((0, 0, 0), await Counts());
        });

    private static readonly DateOnly Day = new(2026, 1, 1);

    private static ObservationEvidence Evidence(string key, string locator) => new(key, locator, "official_record", Day, []);

    private static ObservationSnapshot Map(string source, string[] row, string locator, char digest)
    {
        var document = new ObservationDocument("publication", "1", source, "Registre des emplois",
            $"https://example.test/{source}", "Licence ouverte", DateTimeOffset.UtcNow, Day, new string(digest, 64));
        Observation[] observations =
        [
            new PersonObservation(Evidence("name-" + row[0], locator), row[0], row[1], row[2], MentionPositionKey: row[3]),
            new PersonObservation(Evidence("name-" + row[4], "member"), row[4], "Ari", "Fictif",
                OfficialId: new PersonRegistration("membership-register", row[4], true)),
            new OrganizationObservation(Evidence("chamber", "institution"), row[6], "Chambre fictive",
                "parliamentary_chamber", "public", null, [], []),
            new PositionObservation(Evidence(row[5], "mandate"), row[4], row[6], "Député", "parliamentary_mandate",
                "observed_current", Day, EffectiveFromPrecision: "day"),
            new PositionObservation(Evidence(row[3], locator), row[0], row[6], "Collaboration parlementaire",
                "parliamentary_collaboration", "unknown", EmployerPersonKey: row[4], EmployerPositionKey: row[5])
        ];
        return new(source, document, observations, observations.Length, 0, new Dictionary<string, int>());
    }
}
