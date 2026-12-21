using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DocumentBatchRecoveryTests
{
    [PostgreSqlFact]
    public Task PartialExpirationReusesThePaidReadingAndResubmitsOnlyTheUnexecutedLine() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string firstHolder = "Camille Témoin";
            const string secondHolder = "Alix Fictivel";
            const string passage = "Présidente du Conseil.";
            const string question = """[{"n":1,"fonction":"Présidente","citations":[{"passage":2,"citation":"Présidente du Conseil."}]}]""";
            const decimal lineCost = 0.000009m;

            static string Holder(JsonElement body) =>
                JsonElement.Parse(body.GetProperty("input").GetString()!).GetProperty("passages")[0].GetString()!;

            var expire = true;
            using var provider = new BatchReplies(body => JsonSerializer.Serialize(
                new PositionReview("Présidente", "Conseil", null, null, true, true,
                    [new(1, Holder(body)), new(2, passage)], 1, Holder(body), "exercice"), JsonSerializerOptions.Web))
            {
                Expires = body => expire && Holder(body) == secondHolder,
                ErrorsAvailable = false
            };
            using var http = new HttpClient(provider);
            var luna = new LunaResponses(http, "test", "qualification", false);
            var policy = new DocumentBatchSource("minutes", () => true,
                (_, ids, _) => Task.FromResult(ids.ToHashSet()), (_, _) => Task.FromResult<SnapshotResult?>(null));

            async Task<DocumentApproval> Capture(string key, string holder)
            {
                var input = JsonSerializer.Serialize(new
                {
                    Contract = "document-v1",
                    Authorization = "qualification",
                    luna.Destination,
                    Passages = new[] { holder, passage },
                    Groups = Array.Empty<string>(),
                    Aliases = new[] { "document:" + key }
                });
                return await db.QuerySingleAsync<DocumentApproval>("""
                    INSERT INTO ingestion.source (key) VALUES ('minutes') ON CONFLICT DO NOTHING;
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                        sha256, analysis_input)
                    VALUES ('minutes', @key, '1', 'council', 'session', 'https://example.test/' || @key, 'test', now(),
                        @digest, @input::jsonb);
                    SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
                    FROM ingestion.available_document_reading WHERE source = 'minutes' AND @key = ANY(document_keys)
                    """, new { key, digest = DocumentExtraction.Digest(input), input });
            }

            Task<(string Outcome, Guid? Attempt, PositionReview[] Witnesses)> Read(DocumentApproval approval, bool offline = false) =>
                new DocumentExtraction(dataSource, offline ? null : luna).VerifyAsync(approval, question,
                    PositionReviewKind.Document, () => true, default);

            Task<(decimal Reserved, decimal Settled)> Budget() => db.QuerySingleAsync<(decimal, decimal)>("""
                SELECT coalesce(sum(reserved_usd), 0), coalesce(sum(settled_usd), 0) FROM knowledge.document_analysis_daily_budget
                """);

            var first = await Capture("first", firstHolder);
            var second = await Capture("second", secondHolder);
            Assert.Equal("BatchPending", (await Read(first)).Outcome);
            Assert.Equal("BatchPending", (await Read(second)).Outcome);
            Assert.Equal(0, provider.Calls);
            var reservation = (await Budget()).Reserved / 2;
            Assert.True(reservation > lineCost);

            // Both requests share one batch. The output arrives before the error file.
            for (var pass = 0; pass < 3; pass++)
            {
                await db.ExecuteAsync("UPDATE knowledge.document_analysis_remote_batch SET next_check_at = statement_timestamp()");
                await new DocumentBatches(dataSource, luna, new Dictionary<string, DocumentBatchSource> { [policy.Source] = policy }, null)
                    .ProcessAsync(default);
            }
            Assert.Equal(2, provider.Calls);
            Assert.Equal(3, provider.RemainingFiles);
            Assert.Equal((2, 1), await db.QuerySingleAsync<(int, int)>("""
                SELECT count(*)::int, count(DISTINCT remote_batch_id)::int FROM knowledge.document_analysis_attempt
                """));
            Assert.Equal((reservation, lineCost), await Budget());
            var paid = await Read(first, offline: true);
            Assert.Equal("verified", paid.Outcome);
            Assert.Equal(firstHolder, Assert.Single(paid.Witnesses).Titulaire);

            // The explicit expiration, rather than an absent response, releases the reservation.
            provider.ErrorsAvailable = true;
            Assert.True(await BatchReplies.DrainAsync(dataSource, luna, policy));
            Assert.Equal((0m, lineCost), await Budget());
            Assert.Equal(0, provider.RemainingFiles);
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT a.status = 'retryable_failure' AND a.settled_cost_usd = 0
                    AND q.outcome = 'openai-batch-unexecuted' AND q.continuation IS NULL AND q.attempts = 0
                FROM knowledge.document_analysis_attempt a JOIN knowledge.enrichment_request q
                  ON q.kind = a.origin_kind AND q.request_key = a.origin_request_key
                WHERE q.input_revision = @DocumentId
                """, second));

            expire = false;
            Assert.Equal(paid.Attempt, (await Read(first)).Attempt);
            Assert.Equal("BatchPending", (await Read(second)).Outcome);
            Assert.Equal(2, provider.Calls);
            Assert.Equal((reservation, lineCost), await Budget());
            Assert.True(await BatchReplies.DrainAsync(dataSource, luna, policy));
            var resumed = await Read(second, offline: true);
            Assert.Equal("verified", resumed.Outcome);
            Assert.Equal(secondHolder, Assert.Single(resumed.Witnesses).Titulaire);
            Assert.Equal(paid.Attempt, (await Read(first, offline: true)).Attempt);
            Assert.Equal(3, provider.Calls);
            Assert.Equal(0, provider.RemainingFiles);
            Assert.Equal((0m, 2 * lineCost), await Budget());
            Assert.Equal([1, 2], await db.QueryAsync<int>("""
                SELECT count(*)::int FROM knowledge.document_analysis_attempt a
                JOIN knowledge.document_analysis_remote_batch b ON a.remote_batch_id = b.id
                WHERE b.phase = 'done' GROUP BY b.id ORDER BY count(*)
                """));
        });
}
