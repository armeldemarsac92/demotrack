using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class DocumentAnalysisStoreTests
{
    [PostgreSqlFact]
    public Task OnlyAnExplicitlyReplayableLookupStartsANewCycle() =>
        WithDatabase(async (dataSource, db) =>
        {
            await db.ExecuteAsync("""
                INSERT INTO knowledge.enrichment_request
                    (kind, request_key, input_revision, priority, attempts, lease_token, lease_expires_at)
                SELECT 'lookup', key, 1, 1, 6, gen_random_uuid(), statement_timestamp() - interval '1 minute'
                FROM (VALUES ('allowed'), ('ineligible')) AS requests(key)
                """);

            await new EnrichmentQueue(dataSource).RecoverExpiredAsync("lookup", 2, 4,
                "SELECT 1 WHERE r.request_key = 'allowed'", default);

            Assert.Equal(["allowed"], await db.QueryAsync<string>("""
                SELECT request_key FROM knowledge.enrichment_request
                WHERE attempts = 0 AND lease_token IS NULL AND next_attempt_at > statement_timestamp() + interval '3 hours'
                """));
        });

    [PostgreSqlFact]
    public Task ConcurrentReservationsDeferOneJobAndRestartFromThePersistedResponse() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            await db.ExecuteAsync("""
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day, settled_usd)
                VALUES ((clock_timestamp() AT TIME ZONE 'Europe/Paris')::date, 9.40);
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
                VALUES ('document', 'first', 1, 1), ('document', 'second', 1, 1);
                """);
            var queue = new EnrichmentQueue(dataSource);
            var store = new DocumentAnalysisStore(dataSource);
            var first = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync("document", token));
            var second = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync("document", token));
            var inputs = new[]
            {
                new DocumentAnalysisInput(new string('a', 64), "test", "1", "1", "1"),
                new DocumentAnalysisInput(new string('b', 64), "test", "1", "1", "1")
            };
            var starts = await Task.WhenAll(
                store.BeginAsync(first, inputs[0], new OpenAiRequest("""{"input":"first"}""", 0.40m, "test", "qualification"), token),
                store.BeginAsync(second, inputs[1], new OpenAiRequest("""{"input":"second"}""", 0.40m, "test", "qualification"), token));
            var accepted = Assert.Single(starts, start => start.Kind == DocumentAnalysisStartKind.BatchPending);
            Assert.Single(starts, start => start.Kind == DocumentAnalysisStartKind.BudgetDeferred);
            var attempt = Assert.IsType<DocumentAnalysisAttempt>(accepted.Attempt);
            var index = Array.IndexOf(starts, accepted);
            var winner = index == 0 ? first : second;
            var deferred = index == 0 ? second : first;
            Assert.Equal(0.40m, await db.QuerySingleAsync<decimal>(
                "SELECT reserved_usd FROM knowledge.document_analysis_daily_budget"));

            // No lease is needed during a remote job. Even at the retry limit a paid response can resume.
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET attempts = 6
                WHERE request_key = @RequestKey
                """, new { winner.RequestKey });
            await queue.RecoverExpiredAsync("document", 1, 1, "SELECT 1", token);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT attempts = 6 AND lease_token IS NULL AND continuation IS NOT NULL AND outcome = 'openai-batch'
                FROM knowledge.enrichment_request WHERE request_key = @RequestKey
                """, new { winner.RequestKey }));
            Assert.Null(await queue.ClaimAsync("document", token));
            const string response = """{"status":"completed","value":"direction"}""";
            await store.RecordResponseAsync(attempt.Id, response, "test", "{}", null, token);

            // No pool is shared between calls. A new worker only has the persisted state.
            var restartedQueue = new EnrichmentQueue(dataSource);
            var restarted = new DocumentAnalysisStore(dataSource);
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT attempts = 0 AND lease_token IS NULL AND outcome = 'openai-daily-budget'
                    AND next_attempt_at = (((statement_timestamp() AT TIME ZONE 'Europe/Paris')::date + 1)::timestamp
                        AT TIME ZONE 'Europe/Paris')
                FROM knowledge.enrichment_request WHERE request_key = @RequestKey
                """, new { deferred.RequestKey }));
            var recovery = Assert.IsType<EnrichmentClaim>(await restartedQueue.ClaimAsync("document", token));
            Assert.Equal(winner.RequestKey, recovery.RequestKey);
            var resumed = await restarted.BeginAsync(recovery, inputs[index], null, token);
            Assert.Equal(DocumentAnalysisStartKind.Reuse, resumed.Kind);
            Assert.Equal(attempt.Id, resumed.Attempt?.Id);
            using var converted = JsonDocument.Parse(resumed.Attempt!.ResponseJson!);
            Assert.Equal("direction", converted.RootElement.GetProperty("value").GetString());
            Assert.True(await restartedQueue.FinishAsync(recovery, "converted", token));

            await restarted.RecordResponseAsync(attempt.Id, response, "test", "{}", 0.10m, token);
            await restarted.RecordResponseAsync(attempt.Id, response, "test", "{}", 0.10m, token);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            Assert.Equal(9.50m, await db.QuerySingleAsync<decimal>(
                "SELECT reserved_usd + settled_usd FROM knowledge.document_analysis_daily_budget"));
            Assert.Equal(deferred.RequestKey, (await restartedQueue.ClaimAsync("document", token))?.RequestKey);
        });

    [PostgreSqlFact]
    public Task OneLeaseCannotPayTwiceAndTheSecondJobWaitsForTheSharedResponse() =>
        WithDatabase(async (dataSource, db) =>
        {
            var token = CancellationToken.None;
            await db.ExecuteAsync("""
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority)
                VALUES ('document', 'first', 1, 1), ('document', 'second', 1, 1)
                """);
            var queue = new EnrichmentQueue(dataSource);
            var store = new DocumentAnalysisStore(dataSource);
            var input = new DocumentAnalysisInput(new string('a', 64), "test", "1", "1", "1");
            var request = new OpenAiRequest("{}", 0.40m, "test", "qualification");
            var first = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync("document", token));
            var submission = await store.BeginAsync(first, input, request, token);
            Assert.Equal(DocumentAnalysisStartKind.BatchPending, submission.Kind);
            var changed = await store.BeginAsync(first, input with { ReuseKey = new string('b', 64) }, request, token);
            Assert.Equal(DocumentAnalysisStartKind.Superseded, changed.Kind);

            var second = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync("document", token));
            var pending = await store.BeginAsync(second, input, request, token);
            Assert.Equal(DocumentAnalysisStartKind.BatchPending, pending.Kind);
            Assert.False(await queue.FinishAsync(second, "openai-batch", token));
            Assert.Null(await queue.ClaimAsync("document", token));
            await store.RecordResponseAsync(submission.Attempt!.Id, "{}", null, null, 0.10m, token);
            var resumed = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync("document", token, second.RequestKey));
            Assert.Equal(second.RequestKey, resumed.RequestKey);
            var reuse = await store.BeginAsync(resumed, input, null, token);
            Assert.Equal(DocumentAnalysisStartKind.Reuse, reuse.Kind);
            Assert.Equal(submission.Attempt.Id, reuse.Attempt?.Id);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        });
}
