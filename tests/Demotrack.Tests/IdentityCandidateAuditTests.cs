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

public sealed class IdentityCandidateAuditTests
{
    [Fact]
    public void EmptyNormalizedNamesAreNotEvidence() =>
        Assert.Null(PersonNameComparison.Compare(ObservationNames.Normalize("…"), ObservationNames.Normalize("---")));

    [PostgreSqlFact]
    public Task AuditResumesAndRevisitsWithdrawnPeopleWithoutConfirmingHomonyms() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(dataSource, "assemblee", [Person(1, isPrimary: true), Person(2, isPrimary: true), Person(3, isPrimary: true)]);
            var first = await new IdentityCandidateAudit(dataSource).AuditAsync(default, limit: 2);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(2, 2, 0, true), first);
            Assert.Equal(2, await db.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.identity_candidate_review"));
            Assert.NotNull(await db.QuerySingleAsync<Guid?>("SELECT last_id FROM knowledge.identity_audit_cursor"));

            var audit = new IdentityCandidateAudit(dataSource);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(1, 1, 0, false),
                await audit.AuditAsync(default, limit: 2));
            Assert.Null(await db.QuerySingleAsync<Guid?>("SELECT last_id FROM knowledge.identity_audit_cursor"));
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 2
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));

            Assert.Equal(0, (await audit.AuditAsync(default, scheduled: true)).Reviewed);
            await new SnapshotStore(dataSource).WithdrawAsync("assemblee", "observation", "PA999991", default);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(3, 2, 0, false), await audit.AuditAsync(default, scheduled: true));
            Assert.Equal(1, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'inactive' AND observation_id IS NULL AND candidates = '[]'::jsonb
                """));
            Assert.Equal(2, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 1
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review r
                CROSS JOIN LATERAL jsonb_array_elements(r.candidates) candidate
                JOIN knowledge.identity i ON i.id = (candidate->>'MemberId')::uuid
                WHERE i.source_entity_id = 'assemblee:person:PA999991'
                """));
            Assert.Equal(new IdentityCandidateAudit.AuditResult(3, 2, 0, false), await audit.AuditAsync(default));
            Assert.Equal(3, await db.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.identity_candidate_review"));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
        });

    [PostgreSqlFact]
    public Task PublicNameMatchesKeepSourceProofsAndFactsSeparateWithoutTransitiveMatches() =>
        WithDatabase(async (dataSource, db) =>
        {
            var original = Person(1, isPrimary: true) with { GivenName = "Jeanne", FamilyName = "Dumontel" };
            var additional = Person(2, isPrimary: true) with { GivenName = "Jeanne Anne", FamilyName = "Dumontel" };
            var normalized = SenatePerson("12345X", "Jéanne", "DUMONTEL");
            var inverted = SenatePerson("12346X", "Dumontel", "Jeanne");
            var joined = SenatePerson("12347X", "Jeanne", "Du Montel");
            var edit = SenatePerson("12348X", "Jeanne", "Dumotnel");
            const string office = "assemblee:org:commission-fictive";
            await Publish(dataSource, "assemblee", [original, additional,
                new OrganizationObservation(original.Evidence with { ExternalId = office, SourceRecordId = null },
                    office, "Commission fictive", "administrative_service", "public", null, [], []),
                new PositionObservation(original.Evidence with { ExternalId = "direction", SourceRecordId = null },
                    original.SourceEntityId, office, "Direction", "administrative_assignment", "unknown")]);
            await Publish(dataSource, "senat", [normalized, inverted, joined, edit]);

            Task<Guid> Id(PersonObservation person) => db.QuerySingleAsync<Guid>(
                "SELECT id FROM knowledge.identity WHERE source_entity_id = @SourceEntityId", new { person.SourceEntityId });
            var originalId = await Id(original);
            var additionalId = await Id(additional);
            var editId = await Id(edit);
            var audit = new IdentityCandidateAudit(dataSource);
            Assert.False((await audit.AuditAsync(default)).HasMore);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Task<JsonElement> Matches(Guid id) => http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}/name-matches");
            var matches = await Matches(originalId);
            Assert.False(matches.GetProperty("overflow").GetBoolean());
            var items = matches.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(5, items.Length);
            async Task<JsonElement[]> Directory()
            {
                var directory = await http.GetFromJsonAsync<JsonElement>("/api/canonical/directory?kind=person");
                return directory.GetProperty("items").EnumerateArray().ToArray();
            }
            var listed = await Directory();
            Assert.Equal(6, listed.Length);
            var entry = Assert.Single(listed, item => item.GetProperty("id").GetGuid() == originalId);
            Assert.Equal("assemblee", entry.GetProperty("source").GetString());
            Assert.Equal("jeanne dumontel", entry.GetProperty("nameKey").GetString());
            Assert.True(JsonElement.DeepEquals(matches, entry.GetProperty("nameMatches")));

            foreach (var (person, kind, source) in new[]
            {
                (additional, "additional", "assemblee"), (normalized, "normalized", "senat"),
                (inverted, "inverted", "senat"), (joined, "joined", "senat"), (edit, "edit", "senat")
            })
            {
                var id = await Id(person);
                var item = Assert.Single(items, item => item.GetProperty("id").GetGuid() == id);
                Assert.Equal($"{person.GivenName} {person.FamilyName}", item.GetProperty("name").GetString());
                Assert.Equal(source, item.GetProperty("source").GetString());
                Assert.Equal(kind, item.GetProperty("matchKind").GetString());
                var reference = item.GetProperty("sourceReference").GetString();
                await AssertPublishedProofAsync(http, reference, DocumentExtraction.Digest($"{source}:1"), person.Evidence.Locator);

                var reverse = await Matches(id);
                Assert.False(reverse.GetProperty("overflow").GetBoolean());
                var back = Assert.Single(reverse.GetProperty("items").EnumerateArray(),
                    item => item.GetProperty("id").GetGuid() == originalId);
                Assert.Equal(kind, back.GetProperty("matchKind").GetString());
                Assert.Equal("assemblee", back.GetProperty("source").GetString());
                var listedMatch = Assert.Single(listed, row => row.GetProperty("id").GetGuid() == id);
                Assert.Equal(source, listedMatch.GetProperty("source").GetString());
                Assert.Equal(ObservationNames.Normalize($"{person.GivenName} {person.FamilyName}"), listedMatch.GetProperty("nameKey").GetString());
                Assert.True(JsonElement.DeepEquals(reverse, listedMatch.GetProperty("nameMatches")));
            }

            // Sharing a match with Jeanne gives neither an identity proof nor a match between her two variants.
            Assert.DoesNotContain((await Matches(additionalId)).GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == editId);
            Assert.DoesNotContain((await Matches(editId)).GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == additionalId);
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
            var ownPositions = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{originalId}/positions");
            Assert.Equal("Direction", Assert.Single(ownPositions.GetProperty("items").EnumerateArray()).GetProperty("title").GetString());
            var otherPositions = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{editId}/positions");
            Assert.Empty(otherPositions.GetProperty("items").EnumerateArray());

            var editReference = items.Single(item => item.GetProperty("id").GetGuid() == editId)
                .GetProperty("sourceReference").GetString();
            async Task AssertWithdrawn()
            {
                var remaining = await Matches(originalId);
                Assert.False(remaining.GetProperty("overflow").GetBoolean());
                Assert.Equal(items.Where(item => item.GetProperty("id").GetGuid() != editId)
                    .Select(item => item.GetProperty("id").GetGuid()).Order(),
                    remaining.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).Order());
                using var rejected = await http.GetAsync($"/api/canonical/entities/{editId}/name-matches");
                Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
                using var proof = await http.GetAsync("/api/canonical/sources/" + editReference);
                Assert.Equal(HttpStatusCode.NotFound, proof.StatusCode);
                var current = await Directory();
                Assert.DoesNotContain(current, item => item.GetProperty("id").GetGuid() == editId);
                var row = Assert.Single(current, item => item.GetProperty("id").GetGuid() == originalId);
                Assert.True(JsonElement.DeepEquals(remaining, row.GetProperty("nameMatches")));
            }

            await new SnapshotStore(dataSource).WithdrawAsync("senat", "observation", edit.Evidence.ExternalId, default);
            await AssertWithdrawn();
            Assert.False((await audit.AuditAsync(default, scheduled: true)).HasMore);
            await AssertWithdrawn();

            // The same spelling reaches us through an independently named CSV feed.
            const string feed = "staff-register";
            var row = "record-42;Jeanne;Dumotnel".Split(';');
            var replacement = new PersonObservation(
                new ObservationEvidence(row[0], "row 42", "official_record", new DateOnly(2026, 1, 1), []),
                row[0], row[1], row[2], OfficialId: new PersonRegistration("senat", "12348X", IsPrimary: true));
            await Publish(dataSource, feed, [replacement]);
            Assert.True(await new IdentityProjection(dataSource).RebuildAsync(feed, default));
            await audit.AuditAsync(default, scheduled: true);

            var replay = (await Matches(originalId)).GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(items.Select(i => i.GetProperty("matchKind").GetString()).Order(),
                replay.Select(i => i.GetProperty("matchKind").GetString()).Order());
            var fromFeed = Assert.Single(replay, item => item.GetProperty("source").GetString() == feed);
            Assert.Equal(await Id(replacement), fromFeed.GetProperty("id").GetGuid());
            Assert.Equal("edit", fromFeed.GetProperty("matchKind").GetString());
            await AssertPublishedProofAsync(http, fromFeed.GetProperty("sourceReference").GetString(),
                DocumentExtraction.Digest($"{feed}:1"), replacement.Evidence.Locator);
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
        });

    [PostgreSqlFact]
    public Task BirthEvidenceFiltersLeadsAtItsPrecisionAndFollowsCorrectionsAndWithdrawals() =>
        WithDatabase(async (dataSource, db) =>
        {
            var subject = Person(1, isPrimary: true) with { BirthDate = PersonBirthDate.ParseIso("1974-04-03", "fiche/naissance") };
            var namesake = Person(2, isPrimary: true) with { BirthDate = PersonBirthDate.ParseIso("1974-05", "fiche/naissance") };
            var peer = SenatePerson("12345X", subject.GivenName, subject.FamilyName) with
            {
                BirthDate = PersonBirthDate.ParseIso("1974", "registre/naissance")
            };
            await Publish(dataSource, "assemblee", [subject, namesake]);
            await Publish(dataSource, "senat", [peer]);

            var audit = new IdentityCandidateAudit(dataSource);
            var id = await db.QuerySingleAsync<Guid>(
                "SELECT id FROM knowledge.identity WHERE source_entity_id = @SourceEntityId", new { subject.SourceEntityId });
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            async Task<string[]> Sources()
            {
                var response = await http.GetStringAsync($"/api/canonical/entities/{id}/name-matches");
                Assert.DoesNotContain("1974", response);
                Assert.DoesNotContain("naissance", response);
                using var result = JsonDocument.Parse(response);
                return result.RootElement.GetProperty("items").EnumerateArray()
                    .Select(item => item.GetProperty("source").GetString()!).ToArray();
            }

            Assert.Equal(3, (await audit.AuditAsync(default, scheduled: true)).Reviewed);
            Assert.Equal(["senat"], await Sources());
            Assert.Equal(1, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM ingestion.person_birth_date
                WHERE value = '1974-04-03' AND precision = 'day' AND locator = 'fiche/naissance'
                """));

            var correction = peer with { BirthDate = PersonBirthDate.ParseIso("1974-04-04", "registre/naissance") };
            await Publish(dataSource, "senat", [correction], edition: 2);
            Assert.Empty(await Sources());
            Assert.Equal(3, (await audit.AuditAsync(default, scheduled: true)).Reviewed);
            Assert.Empty(await Sources());
            Assert.Equal(4, await db.QuerySingleAsync<int>("SELECT count(*) FROM ingestion.person_birth_date"));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));

            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("senat", "observation", peer.Evidence.ExternalId, default);
            Assert.Equal(2, await db.QuerySingleAsync<int>("SELECT count(*) FROM ingestion.person_birth_date"));
            await store.WithdrawAsync("assemblee", "document", "assemblee", default);
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT count(*) FROM ingestion.person_birth_date"));
        });

    [PostgreSqlFact]
    public Task OverflowCountsProvenGroupsAndRetainsOneCurrentWitnessPerTarget() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(dataSource, "assemblee", Enumerable.Range(1, 22).Select(number => Person(number, isPrimary: true)).ToArray());
            await Publish(dataSource, "assemblee-archives", [Person(1, isPrimary: false)]);
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
            var audit = new IdentityCandidateAudit(dataSource);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(23, 0, 23, false), await audit.AuditAsync(default));
            Assert.Equal(23, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'overflow' AND jsonb_array_length(candidates) = 21
                """));

            var personId = await db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity
                WHERE source = 'assemblee' AND source_entity_id = 'assemblee:person:PA999991'
                """);
            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var matches = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{personId}/name-matches");
            Assert.True(matches.GetProperty("overflow").GetBoolean());
            Assert.Empty(matches.GetProperty("items").EnumerateArray());

            const string split = """
                [{
                  "left": {"source":"assemblee","sourceEntityId":"assemblee:person:PA999991"},
                  "right":{"source":"assemblee","sourceEntityId":"assemblee:person:PA999992"},
                  "reason":"Homonymie vérifiée"
                }]
                """;
            var exclusions = new IdentityExclusions(dataSource);
            Assert.Equal(1, await exclusions.ApplyAsync(false, new StringReader(split), default));
            await audit.AuditAsync(default, scheduled: true);
            matches = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{personId}/name-matches");
            Assert.False(matches.GetProperty("overflow").GetBoolean());
            Assert.Equal(20, matches.GetProperty("items").GetArrayLength());
            Assert.Equal(1, await exclusions.ApplyAsync(true, new StringReader(split), default));

            await new SnapshotStore(dataSource).WithdrawAsync("assemblee", "observation", "PA1000012", default);
            Assert.Equal(new IdentityCandidateAudit.AuditResult(23, 22, 0, false), await audit.AuditAsync(default));
            Assert.Equal(22, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review
                WHERE outcome = 'candidate' AND jsonb_array_length(candidates) = 20
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review r
                WHERE EXISTS (
                    SELECT FROM jsonb_array_elements(r.candidates) candidate
                    GROUP BY candidate->>'RepresentativeId' HAVING count(*) > 1
                ) OR EXISTS (
                    SELECT FROM jsonb_array_elements(r.candidates) candidate
                    WHERE NOT EXISTS (
                        SELECT FROM read_model.published_identity p
                        WHERE (p.entity_id, p.observation_id) =
                              ((candidate->>'MemberId')::uuid, (candidate->>'MemberObservationId')::bigint)
                    )
                )
                """));
            Assert.Equal(0, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate_review r
                JOIN knowledge.identity i ON i.id = r.entity_id
                CROSS JOIN LATERAL jsonb_array_elements(r.candidates) candidate
                JOIN knowledge.identity witness ON witness.id = (candidate->>'MemberId')::uuid
                WHERE i.source_entity_id = 'assemblee:person:PA999991'
                  AND witness.source_entity_id = i.source_entity_id
                """));
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT count(*) FROM read_model.current_person_link"));
        });

    private static PersonObservation Person(int number, bool isPrimary)
    {
        var pa = $"PA{999990 + number}";
        return new PersonObservation(
            new ObservationEvidence(pa, "fiche", "official_record", new DateOnly(2026, 1, 1), [], SourceRecordId: pa),
            "assemblee:person:" + pa, "Camille", "Exemple", OfficialId: new PersonRegistration("assemblee", pa, isPrimary));
    }

    private static PersonObservation SenatePerson(string id, string givenName, string familyName) => new(
        new ObservationEvidence(id, "fiche " + id, "official_record", new DateOnly(2026, 1, 1), [], SourceRecordId: id),
        "senat:person:" + id, givenName, familyName, OfficialId: new PersonRegistration("senat", id, IsPrimary: true));

    private static async Task Publish(NpgsqlDataSource dataSource, string source, Observation[] observations, int edition = 1)
    {
        var day = new DateOnly(2026, 1, edition);
        var document = new ObservationDocument(source, "1", "Test", "Registre", $"https://example.test/{source}",
            "Test", DateTimeOffset.UtcNow, day, DocumentExtraction.Digest($"{source}:{edition}"));
        var accepted = await new SnapshotStore(dataSource).AcceptAsync(
            new(source, document, observations, observations.Length, 0, new Dictionary<string, int>()), default);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);
    }
}
