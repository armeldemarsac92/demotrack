using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

internal static class PostgreSqlTest
{
    private const string DatabaseVariable = "DEMOTRACK_TEST_ANALYSIS_POSTGRES";

    internal static async Task<WebApplication> StartApiAsync(NpgsqlDataSource dataSource)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.Services.AddSingleton(dataSource);
        builder.Services.AddSingleton<CanonicalReads>();
        var app = builder.Build();
        CanonicalReads.MapCanonicalReads(app);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }

    internal static async Task AssertPublishedProofAsync(HttpClient client, string? reference, string sha256, string locator)
    {
        Assert.NotEmpty(reference!);
        var proof = await client.GetFromJsonAsync<JsonElement>("/api/canonical/sources/" + reference);
        Assert.Equal(sha256, proof.GetProperty("sha256").GetString());
        Assert.Equal(locator, proof.GetProperty("locator").GetString());
    }

    internal static async Task WithDatabase(Func<NpgsqlDataSource, NpgsqlConnection, Task> test, bool qualification = true)
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(DatabaseVariable)!)
        {
            Database = "postgres",
            Pooling = false
        };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        settings.Database = $"{(qualification ? "demotrack_qualification_test" : "demotrack_test")}_{Guid.NewGuid():N}";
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
