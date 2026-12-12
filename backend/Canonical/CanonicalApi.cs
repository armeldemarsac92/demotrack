using System.Threading.RateLimiting;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalApi
{
    public static void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddProblemDetails();
        services.AddOpenApi();
        CanonicalOutputCache.Register(services, configuration);
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetConcurrencyLimiter("public-api",
                    _ => new ConcurrencyLimiterOptions { PermitLimit = 16, QueueLimit = 4 }));
        });
        CanonicalHost.RegisterEnrichment(services);
        CanonicalHost.RegisterImports(services);
        services.AddSingleton<CollectionScheduleStore>();
        services.AddSingleton<PostgreSqlOutbox>();
        services.AddSingleton<IdentityProjection>();
        services.AddSingleton<CanonicalMaintenance>();
        services.AddSingleton<CanonicalIdentityExclusions>();
        services.AddSingleton<CanonicalReads>();
        services.AddSingleton<CanonicalIdentityReads>();
        services.AddSingleton<CanonicalParliamentReads>();
        services.AddSingleton<CanonicalAmendmentReads>();
        services.AddSingleton<CanonicalProcurementReads>();
        services.AddSingleton<CanonicalBodaccReads>();
        services.AddSingleton<CanonicalGraphStore>();
        services.AddSingleton<CanonicalSearch>();
        services.AddSingleton<CanonicalLobbyingReads>();
        services.AddSingleton<CanonicalAssemblyCollaborations>();
        services.AddSingleton<CanonicalDeclaredCollaborations>();
        services.AddSingleton<CanonicalSharedEmployers>();
        services.AddSingleton<CanonicalPreventionReads>();
        services.AddSingleton<CanonicalPublicationReads>();
        services.AddSingleton<CanonicalDirectoryReads>();
        services.AddSingleton<CanonicalPublicEvidence>();
    }

    public static async Task<int> RunAsync(WebApplication app)
    {
        app.UseExceptionHandler();
        if (!string.IsNullOrWhiteSpace(app.Configuration.GetConnectionString("Redis")))
            app.UseOutputCache();
        app.UseRateLimiter();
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
        {
            CanonicalReads.MapCanonicalReads(app);
            CanonicalIdentityReads.MapRoutes(app);
            CanonicalParliamentReads.MapRoutes(app);
            CanonicalAmendmentReads.MapRoutes(app);
            CanonicalProcurementReads.MapRoutes(app);
            CanonicalLegalUnits.MapCanonicalReads(app);
            CanonicalBodaccReads.MapRoutes(app);
            CanonicalGraphEndpoints.Map(app);
            CanonicalSearch.MapRoutes(app);
            CanonicalLobbyingReads.MapRoutes(app);
            CanonicalAssemblyCollaborations.MapRoutes(app);
            CanonicalDeclaredCollaborations.MapRoutes(app);
            CanonicalSharedEmployers.MapRoutes(app);
            CanonicalPreventionReads.MapRoutes(app);
            CanonicalPublicationReads.MapRoutes(app);
            CanonicalDirectoryReads.MapRoutes(app);
            CanonicalPublicEvidence.MapRoutes(app);
        }

        await app.RunAsync();
        return 0;
    }
}
