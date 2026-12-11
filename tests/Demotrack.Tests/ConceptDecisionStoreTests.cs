using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class ConceptDecisionStoreTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task DifferePuisReprendLeMemeJugementSousLeBudgetCommun()
    {
        var token = CancellationToken.None;
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_c_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            { Database = "postgres" }.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var store = new ConceptDecisionStore(dataSource);
            var queue = new EnrichmentQueue(dataSource);
            Task<EnrichmentClaim?> Claim() => queue.ClaimAsync(ConceptDecisionStore.Kind, ConceptDecisionStore.Kind, token);

            var left = new ConceptDecisionDescription("DRH", "direction de la fonction ressources humaines");
            var right = new ConceptDecisionDescription("Directeur des ressources humaines", left.Scope);
            var key = await store.QueueAsync(new(left, right), token);
            Assert.Equal(key, await store.QueueAsync(new(right, left), token));

            await connection.ExecuteAsync("""
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day, reserved_usd)
                VALUES ((clock_timestamp() AT TIME ZONE 'Europe/Paris')::date, 10)
                """);
            var deferred = Assert.IsType<EnrichmentClaim>(await Claim());
            Assert.Equal(DocumentAnalysisStartKind.BudgetDeferred, (await store.BeginAsync(deferred, true, token)).Kind);
            Assert.Null(await Claim());
            Assert.Equal(0, await connection.QuerySingleAsync<int>("SELECT attempts FROM knowledge.enrichment_request"));

            await connection.ExecuteAsync("UPDATE knowledge.document_analysis_daily_budget SET reserved_usd = 0");
            var claimed = Assert.IsType<EnrichmentClaim>(await Claim());
            var started = await store.BeginAsync(claimed, true, token);
            Assert.Equal(DocumentAnalysisStartKind.Submit, started.Kind);
            Assert.True(await connection.QuerySingleAsync<decimal>(
                "SELECT reserved_usd FROM knowledge.document_analysis_daily_budget") > 0m);

            var attempts = new DocumentAnalysisStore(dataSource);
            await attempts.MarkUnknownAsync(started.Attempt!.Id, token, "req_test");
            await connection.ExecuteAsync("UPDATE knowledge.enrichment_request SET lease_expires_at = clock_timestamp()");
            Assert.Null(await Claim());
            Assert.Equal("openai-outcome-unknown",
                await connection.QuerySingleAsync<string>("SELECT outcome FROM knowledge.enrichment_request"));
            Assert.Equal("req_test", await connection.QuerySingleAsync<string>("SELECT remote_id FROM knowledge.document_analysis_attempt"));
            Assert.True(await connection.QuerySingleAsync<bool>("""
                SELECT budget_day = (submitted_at AT TIME ZONE 'Europe/Paris')::date FROM knowledge.document_analysis_attempt
                """));

            const string response = """{"answers":[{"name":"same_professional_concept","type":"predicate","probability":0.97}]}""";
            await store.RecordResponseAsync(started.Attempt!.Id, response, "req_test", null, 0.000032m, new(0.97m, false), token);
            var recovered = Assert.IsType<EnrichmentClaim>(await Claim());
            Assert.True(recovered.ResumeResponse);
            var reused = await store.BeginAsync(recovered, false, token);
            Assert.Equal(DocumentAnalysisStartKind.Reuse, reused.Kind);
            Assert.Equal(started.Attempt.Id, reused.Attempt!.Id);
            Assert.Equal(response, reused.Attempt.ResponseJson);
            Assert.True(await queue.FinishAsync(recovered, "concept-judgment-recorded", token));
            Assert.Null(await Claim());
            Assert.Equal(0.97m, await connection.QuerySingleAsync<decimal>("SELECT probability FROM knowledge.concept_decision_question"));
            Assert.Equal(0.000032m, await connection.QuerySingleAsync<decimal>("SELECT settled_usd FROM knowledge.document_analysis_daily_budget"));
            Assert.Equal(0m, await connection.QuerySingleAsync<decimal>("SELECT reserved_usd FROM knowledge.document_analysis_daily_budget"));
            Assert.Equal(1, await connection.QuerySingleAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

            var second = new ConceptDecisionPair(left, right with { Scope = "formation et recrutement seulement" });
            var rejectedKey = await store.QueueAsync(second, token);
            var rejectedClaim = Assert.IsType<EnrichmentClaim>(await Claim());
            var rejected = await store.BeginAsync(rejectedClaim, true, token);
            await attempts.RecordFailureAsync(rejected.Attempt!.Id, "openai-access-rejected", retryable: true, token);
            Assert.True(await queue.FinishAsync(rejectedClaim, "openai-access-rejected", token));
            Assert.Null(await Claim());
            Assert.Equal(rejectedKey, await store.QueueAsync(second, token));
            Assert.Equal(rejectedKey, Assert.IsType<EnrichmentClaim>(await Claim()).RequestKey);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Définir {DatabaseVariable} vers une instance PostgreSQL de test.";
        }
    }
}
