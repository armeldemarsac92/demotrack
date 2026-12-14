using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["worker"])
            return await CanonicalWorker.RunAsync();

        var runApi = args is [] or ["api"];
        var importDila = args is ["import", DilaConnector.Source];
        if (!runApi && !importDila && (args is not (["migrate"] or ["qualify-mobility"] or ["qualify-document"] or ["rebuild", _] or ["withdraw", _, "document" or "observation"])
            || args.Any(string.IsNullOrWhiteSpace)))
        {
            Console.Error.WriteLine("Demotrack canonical [api|worker|migrate|import dila|qualify-document|qualify-mobility|rebuild <source>|withdraw <source> <document|observation>]");
            return 2;
        }

        var builder = WebApplication.CreateBuilder();
        Configure(builder, "demotrack-canonical", 32, prepareReads: runApi);
        if (importDila)
            DilaObservations.Register(builder.Services);

        var redis = builder.Configuration.GetConnectionString("Redis");
        if (runApi)
        {
            builder.Services.AddApiServices();
            builder.Services.AddSingleton<CanonicalReads>();
            if (!string.IsNullOrWhiteSpace(redis))
                CanonicalOutputCache.Register(builder.Services, redis);
        }

        await using var app = builder.Build();
        var token = app.Lifetime.ApplicationStopping;
        if (args is ["qualify-mobility" or "qualify-document"])
            return await QualifyAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), app.Configuration,
                args[0] == "qualify-document", token);

        await app.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(token);
        if (importDila)
        {
            var result = await app.Services.GetRequiredService<DilaObservations>().ImportAsync(token);
            if (result is null)
                return 1;

            Console.WriteLine($"Demotrack canonical dila {result.Outcome}, revision {result.Revision}");
            return result.Outcome is "accepted" or "unchanged" ? 0 : 1;
        }
        if (!runApi)
            return await RunCommandAsync(args, app.Services.GetRequiredService<NpgsqlDataSource>(), token);

        app.UseExceptionHandler();
        app.UseRateLimiter();
        if (!string.IsNullOrWhiteSpace(redis))
            CanonicalOutputCache.Use(app);
        app.MapOpenApi();
        app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
        app.MapGet("/health", async (NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(token);
                await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", commandTimeout: 2, cancellationToken: token));
                return Results.Ok(new { status = "ready" });
            }
            catch (NpgsqlException) when (!token.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });
        if (app.Configuration.GetValue("Canonical:PublishReads", true))
            CanonicalReads.MapCanonicalReads(app);
        await app.RunAsync();
        return 0;
    }

    private static async Task<int> QualifyAsync(NpgsqlDataSource dataSource, IConfiguration configuration, bool raw,
        CancellationToken token)
    {
        var database = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database;
        if (database is null || !database.StartsWith("demotrack_qualification_", StringComparison.Ordinal))
            return 2;

        var options = new JsonSerializerOptions
        {
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false
        };
        try
        {
            if (raw)
            {
                var job = await JsonSerializer.DeserializeAsync<ReadingPilot>(Console.OpenStandardInput(), options, token);
                if (job?.Database != database)
                    return 2;
                if (job.Publication is not null)
                {
                    if (job.RawAttemptId is not null)
                        return 2;
                    var admission = await new DocumentAdmission(dataSource).AcceptAsync(job.Approval, job.Publication, token);
                    if (admission is null)
                        return 1;
                    Console.WriteLine($"Demotrack canonical {admission.Outcome}, revision {admission.Revision}");
                    return 0;
                }
                using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                var key = configuration["OPENAI_API_KEY"];
                var settings = configuration.GetSection("Canonical:DocumentAnalysis");
                var project = settings["ProjectId"];
                var region = settings["Region"];
                var luna = !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(project) && region is "Europe" or "Global"
                    ? new LunaResponses(http, key, project, region == "Europe") : null;
                var outcome = await new DocumentExtraction(dataSource, luna).RunAsync(job.Approval, token, job.RawAttemptId);
                Console.WriteLine($"Demotrack canonical {outcome}");
                return outcome is "documented" or "normalized" ? 0 : 1;
            }

            var pilot = await JsonSerializer.DeserializeAsync<MobilityPilot>(Console.OpenStandardInput(), options, token);
            if (pilot?.Database != database || string.IsNullOrWhiteSpace(pilot.RequestKey))
                return 2;

            var result = await new HatvpMobilityOpinionEnrichment(dataSource).QualifyAsync(pilot.RequestKey, pilot.Approval, token);
            if (result is null)
                return 1;
            Console.WriteLine($"Demotrack canonical {result.Outcome}, revision {result.Revision}");
            return 0;
        }
        catch (JsonException)
        {
            return 2;
        }
    }

    private sealed record ReadingPilot(string Database, DocumentApproval Approval, Guid? RawAttemptId = null,
        DocumentPublication? Publication = null);

    private sealed record MobilityPilot(string Database, string RequestKey, MobilityApproval Approval)
    {
        public override string ToString() => nameof(MobilityPilot);
    }

    private static async Task<int> RunCommandAsync(string[] args, NpgsqlDataSource dataSource, CancellationToken token)
    {
        if (args is ["rebuild", var source])
            return await new IdentityProjection(dataSource).RebuildAsync(source, token) ? 0 : 1;

        if (args is ["withdraw", var withdrawalSource, var scope])
        {
            var key = await Console.In.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(key))
            {
                Console.Error.WriteLine("Fournir la clé de la source sur l’entrée standard.");
                return 2;
            }

            await new SnapshotStore(dataSource).WithdrawAsync(withdrawalSource, scope, key, token);
        }

        return 0;
    }

    internal static void Configure(IHostApplicationBuilder builder, string service, int maxPoolSize, bool prepareReads = false)
    {
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(ConnectionString(builder.Configuration, maxPoolSize, prepareReads)));
        builder.Services.AddSingleton<PostgreSqlMigrator>();
        Telemetry.Configure(builder, service);
    }

    private static string ConnectionString(IConfiguration configuration, int maxPoolSize, bool prepareReads)
    {
        var connectionString = configuration.GetConnectionString("Demotrack");
        var settings = connectionString is not null ? new NpgsqlConnectionStringBuilder(connectionString) : new NpgsqlConnectionStringBuilder
        {
            Host = configuration["Postgres:Host"] ?? "localhost",
            Port = configuration.GetValue("Postgres:Port", 5432),
            Database = configuration["Postgres:Database"] ?? "demotrack",
            Username = configuration["Postgres:Username"] ?? "demotrack",
            Password = configuration["Postgres:Password"]
                ?? throw new InvalidOperationException("Configurer Postgres__Password ou ConnectionStrings__Demotrack.")
        };
        if (!settings.ShouldSerialize("Maximum Pool Size"))
            settings.MaxPoolSize = configuration.GetValue("Postgres:MaxPoolSize", maxPoolSize);
        if (prepareReads && !settings.ShouldSerialize("Max Auto Prepare"))
        {
            settings.MaxAutoPrepare = 32;
            if (!settings.ShouldSerialize("Auto Prepare Min Usages"))
                settings.AutoPrepareMinUsages = 2;
        }
        return settings.ConnectionString;
    }
}
