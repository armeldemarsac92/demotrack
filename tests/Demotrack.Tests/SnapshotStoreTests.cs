using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class SnapshotStoreTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task EditionAndEventCommitOnceAndRollBackTogetherIfTheOutboxRejectsTheNextEdition()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "postgres",
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        settings.Database = $"demotrack_qualification_test_{Guid.NewGuid():N}";
        await admin.ExecuteAsync($"CREATE DATABASE {settings.Database}");
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(settings.ConnectionString);
            var token = CancellationToken.None;
            await new PostgreSqlMigrator(dataSource).ApplyAsync(token);
            await using var db = await dataSource.OpenConnectionAsync(token);
            var store = new SnapshotStore(dataSource);
            var first = Edition(1, 'a');
            var accepted = await store.AcceptAsync(first, token);
            Assert.Equal("accepted", accepted.Outcome);
            Assert.Equal(1, accepted.Revision);
            Assert.Equal(3, accepted.Observations);
            var expected = ObservationBatchAccepted.Create(accepted.BatchId!.Value, first.Source, 1);
            var replay = await store.AcceptAsync(first, token);
            Assert.Equal("unchanged", replay.Outcome);
            Assert.Equal(accepted.BatchId, replay.BatchId);

            Assert.Equal("Direction", await db.QuerySingleAsync<string>("""
                SELECT office.title FROM ingestion.position_observation AS office
                JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id)
                    = (office.batch_id, office.person_key)
                JOIN ingestion.organization_observation AS org ON (org.batch_id, org.source_entity_id)
                    = (office.batch_id, office.organization_key)
                WHERE office.batch_id = @BatchId AND person.family_name = 'Exemple' AND org.display_name = 'Service'
                """, new { accepted.BatchId }));

            var next = Edition(2, 'b');
            var position = Assert.IsType<PositionObservation>(next.Observations[^1]);
            var duplicate = position with { Evidence = position.Evidence with { SourceRecordId = "removed" } };
            await db.ExecuteAsync("INSERT INTO ingestion.withdrawal (source, scope, external_id) VALUES ('directory', 'observation', 'removed')");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.AcceptAsync(next with { Observations = [.. next.Observations, duplicate] }, token));

            // Force a failure at the last write, after inserting the new observations and journal entry.
            await db.ExecuteAsync("ALTER TABLE events.outbox ADD CONSTRAINT refuse_next CHECK (status <> 'pending') NOT VALID");
            var failure = await Assert.ThrowsAsync<PostgresException>(() => store.AcceptAsync(next, token));
            Assert.Equal("refuse_next", failure.ConstraintName);

            Assert.Equal(1, await db.QuerySingleAsync<long>("SELECT revision FROM ingestion.source WHERE key = 'directory'"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
            Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.observation"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            Assert.Equal(expected, await db.QuerySingleAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source",
                       revision AS "Revision", contract_version AS "ContractVersion"
                FROM events.event_journal JOIN events.outbox USING (event_id)
                WHERE status = 'pending' AND event_type = 'observation_batch_accepted'
                """));
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database}");
        }
    }

    private static ObservationSnapshot Edition(int day, char digest)
    {
        var date = new DateOnly(2026, 1, day);
        var document = new ObservationDocument("directory", $"edition-{day}", "Test", "Annuaire",
            "https://example.test/directory", "Test", DateTimeOffset.UtcNow, date, new string(digest, 64));
        ObservationEvidence Evidence(string id) => new(id, "page 1", "official_record", date, []);
        return new("directory", document,
            [
                new PersonObservation(Evidence("person"), "p", "Camille", "Exemple"),
                new OrganizationObservation(Evidence("office"), "o", "Service", "administrative_service", "public", null, [], []),
                new PositionObservation(Evidence("role"), "p", "o", "Direction", "administrative_assignment", "observed_current")
            ], 1, 0, new Dictionary<string, int> { ["position"] = 1 });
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
