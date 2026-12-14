using System.Net;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DocumentExtractionTests
{
    private static readonly string[] Passages = ["Le conseil élit sa présidente.", "La fusion reste à l'étude."];

    [Fact]
    public void IncompleteOutputKeepsOnlyWholeFactsQuotedInTheRightPassage()
    {
        var facts = DocumentExtraction.Read(Response("""
            {"fait":"élection","preuves":[{"passage":1,"citation":"élit sa présidente"}]}
            {"fait":"mauvais repère","preuves":[{"passage":1,"citation":"fusion"}]}
            {"fait":"invention","preuves":[{"passage":2,"citation":"fusion approuvée"}]}
            {"fait":"projet","preuves":[{"passage":2,"citation":"reste à l'étude"}]}
            {"fait":"inachevé"
            """, "incomplete"), Passages);

        Assert.Equal(["élection", "projet"], facts.Select(fact => fact.Statement));
    }

    [PostgreSqlFact]
    public Task PaidFactsSurviveReplayButNeverTheWithdrawalOfTheirCapture() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var handler = new Reply();
            using var http = new HttpClient(handler);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var extractor = new DocumentExtraction(source, luna);
            var store = new SnapshotStore(source);
            var approval = await Capture(db, luna, "original");
            Assert.Equal("withdrawn", await extractor.RunAsync(approval with { InputSha256 = new string('b', 64) }, token));
            Assert.Equal("documented", await extractor.RunAsync(approval, token));
            Assert.Equal("documented", await new DocumentExtraction(source, null).RunAsync(approval, token));
            var copy = await Capture(db, luna, "copy");
            Assert.Equal("documented", await extractor.RunAsync(copy, token));
            Assert.Equal(1, handler.Calls);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT jsonb_array_length(anchored_facts) FROM knowledge.document_analysis_attempt"));
            await store.WithdrawAsync("minutes", "observation", "original", token);
            Assert.Equal("withdrawn", await extractor.RunAsync(approval, token));

            Assert.Equal("documented", await extractor.RunAsync(copy, token));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.document_analysis_binding WHERE withdrawn_at IS NULL"));
            await store.WithdrawAsync("minutes", "document", "copy", token);
            // The former charge is no longer reusable, but its erasure is not a ban on a different document.
            Assert.Equal("documented", await extractor.RunAsync(await Capture(db, luna, "independent"), token));
            var next = await Capture(db, luna, "corrected");
            handler.BeforeReply = () => store.WithdrawAsync("minutes", "document", "corrected", token);
            Assert.Equal("withdrawn", await extractor.RunAsync(next, token));
            Assert.Equal(3, handler.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt
                WHERE request_json IS NULL AND response_json IS NULL AND anchored_facts IS NULL AND settled_cost_usd > 0
                """));
        });

    [PostgreSqlFact]
    public Task NormalizationIsBoundToOneExtractionAndReplaysWithoutPayment() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var reader = new DocumentExtraction(source, luna);
            var job = await Capture(db, luna, "first");
            Assert.Equal("documented", await reader.RunAsync(job, token));
            var id = await db.ExecuteScalarAsync<Guid>("SELECT id FROM knowledge.document_raw_facts");

            var other = await Capture(db, luna, "another");
            Assert.Equal("missing-extraction", await reader.RunAsync(other, token, id));
            reply.Text = """{"n":1,"nature":"nomination","fonction":"présidente","titulaire":"Inconnue","date":{"texte":"2024","valeur":null}}""";
            Assert.Equal("normalized", await reader.RunAsync(job, token, id));
            Assert.Equal("présidente", await db.ExecuteScalarAsync<string>("""
                SELECT anchored_facts -> 0 ->> 'fonction' FROM knowledge.document_analysis_attempt
                WHERE raw_attempt_id = @id AND anchored_facts -> 0 ->> 'titulaire' IS NULL
                """, new { id }));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET documentary_generation = 0 WHERE outcome = 'normalized'
                """);
            Assert.Equal("normalized", await new DocumentExtraction(source, null).RunAsync(job, token, id));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_binding AS b JOIN knowledge.document_normalized_facts AS n
                  ON b.attempt_id = n.attempt_id
                WHERE n.raw_attempt_id = @id AND n.facts -> 0 ->> 'fonction' = 'présidente'
                  AND b.reconciliation @> '[{"target":"concept","outcome":"waiting"}]'
                """, new { id }));
            Assert.Equal("documented", await reader.RunAsync(other, token));
            Assert.Equal("normalized", await reader.RunAsync(other, token, id));
            Assert.Equal(2, reply.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.document_analysis_binding WHERE reconciliation IS NOT NULL"));
            await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_attempt SET anchored_facts = '[]', conversion_generation = conversion_generation + 1
                WHERE raw_attempt_id IS NOT NULL
                """);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.document_analysis_binding WHERE reconciliation IS NOT NULL"));
            Assert.Equal(0, await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_attempt SET anchored_facts = '[{"n":1}]' WHERE raw_attempt_id IS NOT NULL
                """));
            var store = new SnapshotStore(source);
            await store.WithdrawAsync("minutes", "document", "first", token);
            await store.WithdrawAsync("minutes", "document", "another", token);
            Assert.Equal(4, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_analysis_attempt AS a
                JOIN knowledge.document_analysis_binding AS b ON b.attempt_id = a.id
                WHERE a.request_json IS NULL AND a.response_json IS NULL AND a.anchored_facts IS NULL AND b.reconciliation IS NULL
                """));
        });

    [PostgreSqlFact]
    public Task ExplicitThrottlingReleasesTheReservationAndDefersTheJob() =>
        WithDatabase(async (source, db) =>
        {
            using var http = new HttpClient(new Reply { Limited = true });
            var luna = new LunaResponses(http, "test", "qualification", false);
            var job = await Capture(db, luna, "first");
            var result = await new DocumentExtraction(source, luna).RunAsync(job, CancellationToken.None);
            Assert.Equal("rate-limited", result);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT budget.reserved_usd = 0 AND attempt.settled_cost_usd = 0 AND attempt.status = 'retryable_failure'
                   AND job.next_attempt_at > now() + interval '4 minutes' AND job.lease_token IS NULL
                FROM knowledge.document_analysis_daily_budget AS budget
                JOIN knowledge.document_analysis_attempt AS attempt USING (budget_day)
                JOIN knowledge.enrichment_request AS job ON job.request_key = attempt.origin_request_key
                """));
        });

    [PostgreSqlFact]
    public Task APartialReadingAddsEvidenceWithoutReplacingAnotherValidFact() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var reader = new DocumentExtraction(source, luna);
            var admission = new DocumentAdmission(source);
            var store = new SnapshotStore(source);
            var projection = new IdentityProjection(source);

            async Task<(DocumentApproval Document, DocumentPublication Publication)> Prepare(string key, string[] roles)
            {
                var lines = roles.Select(role => $"Alix Fictivel est {role} du Conseil fictif.").ToArray();
                var doc = await Capture(db, luna, key, lines);
                reply.Text = string.Join('\n', lines.Select((line, i) =>
                    JsonSerializer.Serialize(new { fait = line, preuves = new[] { new { passage = i + 1, citation = line } } })));
                Assert.Equal("documented", await reader.RunAsync(doc, token));
                var raw = await db.ExecuteScalarAsync<Guid>(
                    "SELECT id FROM knowledge.document_raw_facts WHERE input_document_id = @DocumentId", doc);
                reply.Text = string.Join('\n', roles.Select((role, i) => JsonSerializer.Serialize(new
                {
                    n = i + 1,
                    nature = "exercice",
                    modalite = "affirme",
                    titulaire = "Alix Fictivel",
                    fonction = role,
                    organisme = "Conseil fictif"
                })));
                Assert.Equal("normalized", await reader.RunAsync(doc, token, raw));
                var (id, hash) = await db.QuerySingleAsync<(Guid, string)>("""
                    SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex')
                    FROM knowledge.document_normalized_facts WHERE document_id = @DocumentId
                    """, doc);
                return (doc, new DocumentPublication(id, hash, "notice-1", "Alix", "Fictivel", "assertion",
                    roles.Select((role, i) => new PositionVerification(i + 1, [i + 1], "exercice", role, "Conseil fictif",
                        Aliases: [$"{key}:{i}"])).ToArray(), true));
            }

            Task Project(SnapshotResult batch) => projection.ProjectAsync(
                ObservationBatchAccepted.Create(batch.BatchId!.Value, "minutes", batch.Revision), token);
            async Task<string[]> Titles() => (await db.QueryAsync<string>(
                "SELECT title FROM read_model.position ORDER BY title")).ToArray();

            var (original, first) = await Prepare("first", ["directrice", "membre"]);
            Assert.Null(await admission.AcceptAsync(original, first with { MayPublish = false }, token));
            Assert.Null(await admission.AcceptAsync(original, first with { FactsSha256 = new string('b', 64) }, token));
            var invalid = first.Facts[0] with { Title = "présidente" };
            await Project((await admission.AcceptAsync(original, first with { Facts = [invalid, .. first.Facts] }, token))!);
            var (next, partial) = await Prepare("second", ["directrice"]);
            await Project((await admission.AcceptAsync(next, partial, token))!);
            Assert.Equal("unchanged", (await admission.AcceptAsync(next, partial, token))!.Outcome);
            Assert.Equal(["directrice", "membre"], await Titles());
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.secondary_document_position"));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM read_model.supported_position p
                JOIN ingestion.observation_document d USING (observation_id) WHERE d.document_id = @DocumentId
                """, original));

            var replaced = await db.ExecuteScalarAsync<string>(
                "SELECT external_id FROM knowledge.document_support WHERE 'first:0' = ANY(aliases)");
            var correction = partial with { Facts = [partial.Facts[0] with { Replaces = replaced }] };
            await Project((await admission.AcceptAsync(next, correction, token))!);
            Assert.Equal("unchanged", (await admission.AcceptAsync(next, correction, token))!.Outcome);
            Assert.Equal(["directrice", "membre"], await Titles());
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.secondary_document_position"));
            await store.WithdrawAsync("minutes", "document", "second", token);
            Assert.Null(await admission.AcceptAsync(next, partial, token));
            await projection.RebuildAsync("minutes", token);
            Assert.Equal(["membre"], await Titles());

            await store.WithdrawAsync("minutes", "observation", "former-key", token);
            var revised = first.Facts[1] with { Aliases = ["former-key"] };
            Assert.Null(await admission.AcceptAsync(original, first with { Facts = [revised] }, token));
            Assert.Null(await admission.AcceptAsync(original, first, token));
            Assert.Empty(await Titles());
            Assert.Equal(4, reply.Calls);
        });

    [PostgreSqlFact]
    public Task ADeclaredRoleUsesTheVerifiedRowAuthorWithoutInventingAnEmployerOrADay() =>
        WithDatabase(async (source, db) =>
        {
            var token = CancellationToken.None;
            var reply = new Reply();
            using var http = new HttpClient(reply);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var reader = new DocumentExtraction(source, luna);
            var admission = new DocumentAdmission(source);
            var projection = new IdentityProjection(source);
            var store = new SnapshotStore(source);
            const string line = "Présidente depuis mars 2024";
            async Task<(DocumentApproval, DocumentPublication)> Read(string row, string text, string normalized, PositionVerification fact)
            {
                var field = await Capture(db, luna, row + "/role", [text], ["observation:" + row, "observation:person"]);
                reply.Text = JsonSerializer.Serialize(new { fait = text, preuves = new[] { new { passage = 1, citation = text } } });
                Assert.Equal("documented", await reader.RunAsync(field, token));
                var raw = await db.ExecuteScalarAsync<Guid>(
                    "SELECT id FROM knowledge.document_raw_facts WHERE input_document_id = @DocumentId", field);
                reply.Text = normalized;
                Assert.Equal("normalized", await reader.RunAsync(field, token, raw));
                var (id, hash) = await db.QuerySingleAsync<(Guid, string)>("""
                    SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex')
                    FROM knowledge.document_normalized_facts WHERE document_id = @DocumentId
                    """, field);
                return (field, new(id, hash, "person", "Alix", "Fictivel", "declaration", [fact], true));
            }

            var check = new PositionVerification(1, [1], "exercice", "Présidente", null, "2024-03");
            var (doc, approval) = await Read("row", line, """
                {"n":1,"nature":"exercice","modalite":"affirme","fonction":"Présidente","debut":{"texte":"mars 2024","valeur":"2024-03"}}
                """, check);
            var document = new ObservationDocument("export", "1", "council", "session", "https://example.org/",
                "test", DateTimeOffset.UtcNow, new DateOnly(2024, 5, 1), doc.Sha256);
            var snapshot = new ObservationSnapshot("minutes", document, [
                new PersonObservation(new("person", "header", "declaration", null, []), "person", "Alix", "Fictivel"),
                new PositionObservation(new("row", "row", "declaration", null, []), "person", null, line,
                    "elected_mandate", "unknown"),
                new PositionObservation(new("row2", "row2", "declaration", null, []), "person", null, "Membre",
                    "elected_mandate", "unknown")
            ], 3, 0, new Dictionary<string, int>());
            var original = await store.AcceptAsync(snapshot, token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(original.BatchId!.Value, "minutes", original.Revision), token);

            Assert.Null(await admission.AcceptAsync(doc, approval with { GivenName = "Autre" }, token));
            Assert.Null(await admission.AcceptAsync(doc, approval with { Facts = [check with { StartsOn = "2024-03-01" }] }, token));
            var result = Assert.IsType<SnapshotResult>(await admission.AcceptAsync(doc, approval, token));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "minutes", result.Revision), token);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.identity"));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT p.assertion_kind = 'declaration' AND p.organization_id IS NULL AND detail.effective_from_precision = 'month'
                FROM read_model.position p JOIN ingestion.position_observation detail USING (observation_id)
                WHERE p.title = 'Présidente'
                """));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_edge"));
            var earlier = document with { PublishedOn = new DateOnly(2024, 4, 1), Version = "0" };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(snapshot with { Document = earlier }, token));

            var (next, second) = await Read("row2", "Membre",
                """{"n":1,"nature":"exercice","modalite":"affirme","fonction":"Membre"}""",
                new(1, [1], "exercice", "Membre", null));
            result = Assert.IsType<SnapshotResult>(await admission.AcceptAsync(next, second, token));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "minutes", result.Revision), token);
            Task<IEnumerable<string>> Titles() => db.QueryAsync<string>("SELECT title FROM read_model.position ORDER BY observation_id");
            Assert.Equal([line, "Membre", "Présidente"], await Titles());
            var key = await db.ExecuteScalarAsync<string>("SELECT external_id FROM knowledge.document_support WHERE document_id = @DocumentId", next);
            await store.WithdrawAsync("minutes", "observation", key!, token);
            Assert.Equal([line, "Présidente"], await Titles());
            await store.WithdrawAsync("minutes", "observation", "row2", token);
            Assert.Equal([line, "Présidente"], await Titles());

            var corrected = snapshot with
            {
                Document = document with { Version = "2", PublishedOn = new DateOnly(2024, 6, 1), Sha256 = new string('b', 64) },
                Observations = [new PersonObservation(new("person", "header", "declaration", null, []), "person", "Autre", "Fictivel")],
                Received = 1
            };
            result = await store.AcceptAsync(corrected, token);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "minutes", result.Revision), token);
            Assert.Empty(await Titles());
            await projection.RebuildAsync("minutes", token);
            Assert.Empty(await Titles());
            Assert.Null(await admission.AcceptAsync(doc, approval, token));
        });

    private static async Task<DocumentApproval> Capture(Npgsql.NpgsqlConnection db, LunaResponses luna, string key,
        string[]? passages = null, string[]? aliases = null)
    {
        var input = JsonSerializer.Serialize(new
        {
            Contract = "document-v1",
            Authorization = "qualification",
            luna.Destination,
            Passages = passages ?? (key == "corrected" ? [.. Passages, "Rectificatif."] : Passages),
            Groups = Array.Empty<string>(),
            Aliases = aliases ?? ["observation:" + key]
        });
        await db.ExecuteAsync("""
            INSERT INTO ingestion.source (key) VALUES ('minutes') ON CONFLICT DO NOTHING;
            INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                sha256, analysis_input)
            VALUES ('minutes', @key, '1', 'council', 'session', 'https://example.org/', 'test', now(),
                repeat('a',64), @input::jsonb)
            """, new { key, input });
        return await db.QuerySingleAsync<DocumentApproval>("""
            SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
            FROM ingestion.available_document_reading WHERE source = 'minutes' AND @key = ANY(document_keys)
            """, new { key });
    }

    private static string Response(string text, string status = "completed") => JsonSerializer.Serialize(new
    {
        model = LunaResponses.Model,
        status,
        output = new[] { new { type = "message", role = "assistant", status, content = new[] { new { type = "output_text", text } } } },
        usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
    });

    private sealed class Reply : HttpMessageHandler
    {
        public string Text { get; set; } = """{"fait":"élection","preuves":[{"passage":1,"citation":"élit sa présidente"}]}""";
        public bool Limited { get; init; }
        public int Calls { get; private set; }
        public Func<Task>? BeforeReply { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (Limited)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) } };
            if (BeforeReply is not null)
                await BeforeReply();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Response(Text))
            };
        }
    }
}
