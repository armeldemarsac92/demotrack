using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

public sealed class PositionTypeCatalogTests
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    [PostgreSqlFact]
    public async Task LesFonctionsImporteesEtProposeesAlimententLeReferentiel()
    {
        var token = CancellationToken.None;
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "demotrack_qualification_types_" + Guid.NewGuid().ToString("N"),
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
            var snapshots = new SnapshotStore(dataSource);

            var ordinary = await snapshots.AcceptAsync(Snapshot("ordinary", "test_public_advisory_role"), token);
            await snapshots.AcceptAsync(Snapshot("accented", "médiation"), token);
            await snapshots.AcceptAsync(Snapshot("unaccented", "mediation"), token);
            var reusedAlias = await snapshots.AcceptAsync(Snapshot("reused-alias", "mediation", "mediation"), token);
            var proposedImport = await snapshots.AcceptAsync(Snapshot("proposed-import", "", "MEDIATION"), token);
            var legacy = await snapshots.AcceptAsync(Snapshot("legacy-blank", " "), token);
            var proposals = await Task.WhenAll(
                snapshots.AcceptAsync(Snapshot("proposed-first", "", "Délégué à la médiation"), token),
                snapshots.AcceptAsync(Snapshot("proposed-second", "", " DELEGUE  A LA MEDIATION "), token),
                snapshots.AcceptAsync(Snapshot("proposed-known", "", "Fonction ministerielle"), token));
            Assert.Equal("accepted", ordinary.Outcome);
            Assert.Equal("accepted", legacy.Outcome);
            Assert.All(proposals, result => Assert.Equal("accepted", result.Outcome));

            await using var connection = await dataSource.OpenConnectionAsync(token);
            async Task<string> StoredType(SnapshotResult result) => await connection.QuerySingleAsync<string>("""
                SELECT position_kind FROM ingestion.position_observation WHERE batch_id = @BatchId
                """, new { result.BatchId });
            Task<IReadOnlyList<PositionTypeOption>> ReadTypes() => PositionTypeCatalog.ReadAsync(connection, null, token);
            var proposedType = await StoredType(proposals[0]);
            Assert.Equal(proposedType, await StoredType(proposals[1]));
            Assert.Equal("ministerial_office", await StoredType(proposals[2]));
            Assert.Equal("test_public_advisory_role", await StoredType(ordinary));
            Assert.Equal("mediation", await StoredType(reusedAlias));
            Assert.Equal("médiation", await StoredType(proposedImport));

            var failing = Snapshot("rollback", "", "Médiateur pour le test de rollback");
            var error = await Assert.ThrowsAsync<PostgresException>(() => snapshots.AcceptAsync(failing with
                { Observations = [failing.Observations[1]] }, token));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);

            var options = await ReadTypes();
            Assert.Contains(options, option => option.Code == "test_public_advisory_role");
            Assert.DoesNotContain(options, option => string.IsNullOrWhiteSpace(option.Code));
            Assert.Single(options, option => ObservationNames.Normalize(option.Label) == "delegue a la mediation");
            Assert.DoesNotContain(options, option => option.Label == "Médiateur pour le test de rollback");

            const string deletePosition = "DELETE FROM ingestion.position_observation WHERE batch_id = @BatchId";
            await connection.ExecuteAsync(deletePosition, new { proposals[0].BatchId });
            Assert.Contains(await ReadTypes(), option => option.Code == proposedType);
            await connection.ExecuteAsync(deletePosition, new { proposals[1].BatchId });
            Assert.DoesNotContain(await ReadTypes(), option => option.Code == proposedType);

            // A response submitted before a withdrawal can still carry the retired code.
            var archivedType = Assert.Single(options, option => option.Code == proposedType);
            var reused = await snapshots.AcceptAsync(Snapshot("reused-retired", proposedType, archivedType.Label), token);
            Assert.Equal(proposedType, await StoredType(reused));
            Assert.Contains(archivedType, await ReadTypes());
            await connection.ExecuteAsync(deletePosition, new { reused.BatchId });
            options = await ReadTypes();
            Assert.DoesNotContain(archivedType, options);
            Assert.Contains(options, option => option.Code == "ministerial_office");
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database} WITH (FORCE)");
        }
    }

    private static ObservationSnapshot Snapshot(string suffix, string kind, string? proposedLabel = null)
    {
        var source = "test-position-types-" + suffix;
        var document = new ObservationDocument(source, "1", "test", "Fonctions documentées", "https://example.test",
            "test", DateTimeOffset.UtcNow, null, new string('a', 64));
        var person = new PersonObservation(new("person", "person", "assertion", null, []), "person", "Camille", "Martin");
        var position = new PositionObservation(new("position", "position", "assertion", null, []), "person", null,
            "Fonction documentée", kind, "unknown", PositionTypeLabel: proposedLabel);
        return new(source, document, [person, position], 2, 0, new Dictionary<string, int>());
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
