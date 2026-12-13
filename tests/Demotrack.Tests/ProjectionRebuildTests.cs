using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class ProjectionRebuildTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task RebuildRepairsThePublishedEditionAndLeavesNewRequestsToTheFirstDelivery()
    {
        const string firstSiren = "123456782";
        const string nextSiren = "123456790";
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_rebuild_test_" + Guid.NewGuid().ToString("N"),
            Pooling = false
        };
        var adminSettings = new NpgsqlConnectionStringBuilder(settings.ConnectionString) { Database = "postgres" };
        await using var admin = new NpgsqlConnection(adminSettings.ConnectionString);
        await admin.OpenAsync(token);
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var snapshots = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var maintenance = new CanonicalMaintenance(dataSource, projection, NullLogger<CanonicalMaintenance>.Instance);

            var first = await AcceptAsync(firstSiren, new DateOnly(2025, 1, 1), 'a');
            var rebuilt = await maintenance.RebuildAsync(DilaConnector.Source, token);
            Assert.Empty(await ReadRequestsAsync());
            Assert.False(rebuilt);
            await projection.ProjectAsync(first, token, rebuild: true);
            Assert.Empty(await ReadRequestsAsync());
            Assert.Equal(0, await ReadRevisionAsync());
            Assert.Equal(0, await connection.QuerySingleAsync<int>("SELECT count(*)::int FROM events.consumer_receipts"));

            await projection.ProjectAsync(first, token, deliveryGeneration: 0);
            var prior = await ReadRequestsAsync();
            Assert.Equal(first.EventId, Assert.Single(prior).AdmissionEventId);

            var next = await AcceptAsync(nextSiren, new DateOnly(2025, 1, 2), 'b');
            Assert.True(await maintenance.RebuildAsync(DilaConnector.Source, token));
            Assert.Equal(first.Revision, await ReadRevisionAsync());
            Assert.Equal(prior, await ReadRequestsAsync());
            Assert.False(await connection.QuerySingleAsync<bool>("""
                SELECT EXISTS (SELECT FROM knowledge.batch_publication WHERE batch_id = @ImportId)
                """, next));

            await projection.ProjectAsync(next, token, deliveryGeneration: 0);
            Assert.Equal(next.Revision, await ReadRevisionAsync());
            var current = await ReadRequestsAsync();
            Assert.Equal(new[]
            {
                new DirectoryRequest(firstSiren, first.EventId),
                new DirectoryRequest(nextSiren, next.EventId)
            }, current);
            Assert.True(await maintenance.RebuildAsync(DilaConnector.Source, token));
            Assert.Equal(current, await ReadRequestsAsync());

            async Task<ObservationBatchAccepted> AcceptAsync(string siren, DateOnly publishedOn, char hash)
            {
                var document = new ObservationDocument("dila:fixture", $"rules:1:{publishedOn:yyyy-MM-dd}",
                    "DILA", "Annuaire témoin", "https://lannuaire.service-public.gouv.fr/", "Licence ouverte",
                    DateTimeOffset.UtcNow, publishedOn, new string(hash, 64));
                var service = new OrganizationObservation(new("service-fixture", "/service", "official_record", publishedOn, []),
                    "service-fixture", "Service de qualification", "administrative_service", "public", null, [], [$"siren:{siren}"]);
                var result = await snapshots.AcceptAsync(new ObservationSnapshot(DilaConnector.Source, document, [service],
                    1, 0, new Dictionary<string, int>()), token);
                Assert.Equal("accepted", result.Outcome);
                return ObservationBatchAccepted.Create(result.BatchId!.Value, DilaConnector.Source, result.Revision);
            }

            Task<long> ReadRevisionAsync() => connection.QuerySingleAsync<long>("""
                SELECT coalesce((SELECT revision FROM knowledge.source_projection WHERE source = 'dila'), 0)
                """);

            async Task<DirectoryRequest[]> ReadRequestsAsync() => (await connection.QueryAsync<DirectoryRequest>("""
                SELECT request_key AS Siren, admission_event_id AS AdmissionEventId
                FROM knowledge.enrichment_request WHERE kind = 'entreprises' ORDER BY request_key
                """)).ToArray();
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private sealed record DirectoryRequest(string Siren, Guid? AdmissionEventId);

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Configurer {DatabaseVariable} pour les essais PostgreSQL.";
        }
    }
}
