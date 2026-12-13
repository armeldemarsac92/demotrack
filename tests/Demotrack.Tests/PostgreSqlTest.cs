using Dapper;
using Demotrack.Canonical;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

internal static class PostgreSqlTest
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    internal static async Task WithDatabase(Func<NpgsqlDataSource, NpgsqlConnection, Task> test)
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
            await new PostgreSqlMigrator(dataSource).ApplyAsync(CancellationToken.None);
            await using var db = await dataSource.OpenConnectionAsync();
            await test(dataSource, db);
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE {settings.Database}");
        }
    }

    internal sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DatabaseVariable)))
                Skip = $"Configurer {DatabaseVariable} pour les essais PostgreSQL.";
        }
    }
}
