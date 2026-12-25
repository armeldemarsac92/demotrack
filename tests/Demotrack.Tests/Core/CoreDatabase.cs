using Demotrack.Core;
using Npgsql;

namespace Demotrack.Tests.Core;

// Une base neuve par test. Sans PostgreSQL, ces tests échouent : ils ne sont jamais ignorés.
internal sealed class CoreDatabase : IAsyncDisposable
{
    private readonly string admin;
    private readonly string name = $"demotrack_core_{Guid.NewGuid():N}";
    internal NpgsqlDataSource Source { get; }

    private CoreDatabase()
    {
        admin = Environment.GetEnvironmentVariable("DEMOTRACK_TEST_ANALYSIS_POSTGRES")
            ?? throw new InvalidOperationException("Configurer DEMOTRACK_TEST_ANALYSIS_POSTGRES.");
        Source = Open();
    }

    // Un réservoir de connexions à part, comme celui d'un second programme.
    internal NpgsqlDataSource Open() => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(admin) { Database = name, IncludeErrorDetail = true });

    internal static async Task<CoreDatabase> CreateAsync(bool prepare = true)
    {
        var database = new CoreDatabase();
        await database.AdministerAsync($"CREATE DATABASE {database.name}");
        if (prepare)
            await Database.PrepareAsync(database.Source, default);
        return database;
    }

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        await AdministerAsync($"DROP DATABASE {name} WITH (FORCE)");
    }

    private async Task AdministerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
