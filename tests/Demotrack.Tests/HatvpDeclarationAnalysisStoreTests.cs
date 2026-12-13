using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpDeclarationAnalysisStoreTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task WithdrawsTheCapturedResponseAndPreservesTheOtherPublishedRole()
    {
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_hatvp_analysis_test_" + Guid.NewGuid().ToString("N"),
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
            var store = new DocumentAnalysisStore(dataSource);
            var queue = new EnrichmentQueue(dataSource);
            var snapshots = new SnapshotStore(dataSource);
            var exportSha = new string('a', 64);
            var locator = "/declarations/declaration[1]/activProfCinqDerniereDto/items[1]/items[1]";
            string[] aliases = ["document:filing-fixture", "observation:historical-fixture-role"];
            var payload = JsonSerializer.Serialize(new { Basis = 0, ExportSha256 = exportSha, Locators = new[] { locator }, Aliases = aliases });
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            var digest = Convert.ToHexStringLower(bytes);
            var document = new ObservationDocument(HatvpDeclarationAnalysis.RequestKey, HatvpDeclarationAnalysis.Contract,
                "HATVP", "Déclaration de qualification", HatvpConnector.ExportUrl, "Licence ouverte Etalab", DateTimeOffset.UtcNow,
                PublishedOn: null, digest);
            Assert.Equal("analysis-queued", await store.QueueDocumentAsync(HatvpConnector.Source, document, aliases,
                bytes, null, token, analysisInput: payload));
            var claim = Assert.IsType<EnrichmentClaim>(await queue.ClaimAsync(HatvpConnector.Source, HatvpConnector.Source, token)) with
                { Execution = EnrichmentExecution.Worker };
            var input = new DocumentAnalysisInput(digest, MobilityResponsesClient.Model, HatvpDeclarationAnalysis.Contract,
                "1", "1", null, default, HatvpConnector.ExportUrl, digest, document.Version, InputDocumentId: claim.InputRevision,
                DocumentAliases: aliases, DocumentaryInput: bytes, ExpectedSourceRevision: 0, SourceEditionSha256: exportSha);
            Task<OpenAiRequest?> Prepare(NpgsqlConnection _, NpgsqlTransaction __, CancellationToken ___) =>
                Task.FromResult<OpenAiRequest?>(new OpenAiRequest("{}", 0.4m, "test"));

            var mismatch = await store.BeginAsync(claim, input with { SourceEditionSha256 = new string('b', 64) }, Prepare, token);
            Assert.Equal(DocumentAnalysisStartKind.Superseded, mismatch.Kind);
            var started = await store.BeginAsync(claim, input, Prepare, token);
            Assert.Equal(DocumentAnalysisStartKind.Submit, started.Kind);
            var attempt = Assert.IsType<DocumentAnalysisAttempt>(started.Attempt);
            Assert.True(await store.MaySubmitAsync(attempt.Id, claim, input, token));

            const string response = """{"id":"resp_fixture","status":"completed"}""";
            Assert.True(await store.RecordResponseAsync(attempt.Id, claim, input, response, "resp_fixture", "{}", 0.1m, token));
            var export = document with { ExternalId = "hatvp:fixture", Version = "declarations.xml:v5:" + digest, Sha256 = exportSha };
            var observed = new ObservationSnapshot(HatvpConnector.Source, export,
                [
                    new PersonObservation(new("person-fixture", "/declarations/declaration[1]/general/declarant", "declaration", null, []),
                        "person-fixture", "Prénom", "Exemple"),
                    new PositionObservation(new("new-fixture-role", locator, "declaration", null, []),
                        "person-fixture", null, "Fonction examinée", "professional", "unknown"),
                    new PositionObservation(new("unrelated-fixture-role", locator.Replace("items[1]/items[1]", "items[1]/items[2]"), "declaration", null, []),
                        "person-fixture", null, "Autre fonction", "professional", "unknown")
                ], 1, 0, new Dictionary<string, int>());
            var accepted = await snapshots.AcceptHatvpDeclarationAnalysisAsync(observed, claim, input, attempt.Id, response, token);
            Assert.Equal("accepted", accepted.Outcome);
            Assert.Equal("preserved-current-edition", (await snapshots.AcceptAsync(observed with
                { Document = export with { Version = "declarations.xml:v4" } }, token)).Outcome);

            await connection.ExecuteAsync("""
                INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES ('hatvp', 'observation', 'new-fixture-role');
                """);
            Assert.True(await connection.QuerySingleAsync<bool>("""
                SELECT captured.analysis_input IS NULL AND binding.withdrawn_at IS NOT NULL
                    AND attempt.request_json IS NULL AND attempt.response_json IS NULL AND attempt.settled_cost_usd = 0.1
                FROM knowledge.document_analysis_binding AS binding
                JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
                JOIN ingestion.document AS captured ON captured.id = binding.input_document_id
                WHERE attempt.id = @Id
                """, new { attempt.Id }));
            Assert.Equal(new[] { "unrelated-fixture-role" }, await connection.QueryAsync<string>("""
                SELECT external_id FROM ingestion.public_observation
                WHERE external_id IN ('new-fixture-role', 'unrelated-fixture-role') ORDER BY external_id
                """));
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
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Configurer {DatabaseVariable} pour les essais PostgreSQL.";
        }
    }
}
