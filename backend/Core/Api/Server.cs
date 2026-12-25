using Dapper;
using Demotrack.Core.Collect;
using Npgsql;

namespace Demotrack.Core.Api;

// L'API en lecture seule et le minuteur de la nuit, dans un seul programme.
internal static class Server
{
    internal static WebApplication Create(string[] args, NpgsqlDataSource database, IReadOnlyList<Source> sources, TimeProvider clock)
    {
        var builder = WebApplication.CreateBuilder(args);
        Telemetry.Configure(builder, "demotrack");
        var configuration = builder.Configuration;
        builder.Services.AddSingleton<IHostedService>(services => new Night(database, FileStore.Open(configuration), Fetcher.Client(), sources,
            clock, configuration.GetValue("Demotrack:Night", new TimeOnly(3, 0)), services.GetRequiredService<ILogger<Night>>()) { Pairs = Build.Golden.Read(configuration) });
        var app = builder.Build();
        app.MapGet("/api/etat", (CancellationToken token) => StateAsync(database, token));
        return app;
    }

    internal sealed record State(BuildState? LastBuild, BuildState? Online, SourceState[] Sources);
    internal sealed record BuildState(long Id, DateTime StartedAt, DateTime? FinishedAt, string State, string? Message);
    internal sealed record SourceState(string Source, string License, DateTime CheckedAt, DateOnly? PublishedOn);

    private static async Task<State> StateAsync(NpgsqlDataSource database, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        const string build = "SELECT id, started_at AS StartedAt, finished_at AS FinishedAt, state, message FROM core.build";
        return new(
            await db.QueryFirstOrDefaultAsync<BuildState>(new CommandDefinition($"{build} ORDER BY id DESC LIMIT 1", cancellationToken: token)),
            await db.QueryFirstOrDefaultAsync<BuildState>(new CommandDefinition($"{build} WHERE state = 'publié'", cancellationToken: token)),
            [.. await db.QueryAsync<SourceState>(new CommandDefinition("""
                SELECT source, min(license) AS License, max(checked_at) AS CheckedAt, max(published_on) AS PublishedOn
                FROM core.document GROUP BY source ORDER BY source
                """, cancellationToken: token))]);
    }
}
