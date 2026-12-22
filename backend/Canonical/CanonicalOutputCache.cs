using Microsoft.AspNetCore.OutputCaching;
using Npgsql;
using StackExchange.Redis;

namespace Demotrack.Canonical;

internal static class CanonicalOutputCache
{
    private static readonly string Application = typeof(CanonicalOutputCache).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    internal static void Register(IServiceCollection services, string redis)
    {
        services.AddStackExchangeRedisOutputCache(options =>
        {
            options.ConfigurationOptions = ConfigurationOptions.Parse(redis);
            options.ConfigurationOptions.BacklogPolicy = BacklogPolicy.FailFast;
            options.ConfigurationOptions.AbortOnConnectFail = false;
            options.InstanceName = $"demotrack:{Application}:";
        });
        services.AddOutputCache(Policy);
    }

    internal static void Policy(OutputCacheOptions options) =>
        options.AddBasePolicy(builder => builder
            .With(context => context.HttpContext.Items.ContainsKey(typeof(CanonicalOutputCache)))
            .VaryByValue(context => new("publication", (string)context.Items[typeof(CanonicalOutputCache)]!))
            .Expire(TimeSpan.FromSeconds(30)));

    internal static void Use(WebApplication app)
    {
        var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
        var host = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Host;
        if (host is null || host.Contains(','))
            return;

        // A shared entry is usable only where this instance serves the route.
        app.UseWhen(context => context.GetEndpoint() is RouteEndpoint endpoint &&
            (context.Request.Path.StartsWithSegments("/api/canonical/entities") ||
             context.Request.Path.StartsWithSegments("/api/canonical/graph") ||
             endpoint.RoutePattern.RawText is "/api/canonical/directory" or "/api/canonical/search" or "/api/search" or
                 "/api/canonical/shared-employers" or "/api/shared-employers") &&
            !context.Request.Path.Value!.TrimEnd('/').EndsWith("/declared-collaborations", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsGet(context.Request.Method) && context.Request.Query.All(entry => entry.Value.Count <= 1), branch =>
        {
            branch.Use(async (context, next) =>
            {
                var response = context.Response;
                var token = context.RequestAborted;
                var snapshot = await SnapshotAsync(dataSource, token);
                if (snapshot is null)
                {
                    await next(context);
                    return;
                }

                // Recheck even a hit before sending the first byte. A withdrawal
                // can commit or a proof can expire while the request is in flight.
                context.Items[typeof(CanonicalOutputCache)] = snapshot;
                var client = response.Body;
                using var buffer = new MemoryStream();
                response.Body = buffer;
                try
                {
                    await next(context);
                }
                finally
                {
                    response.Body = client;
                }

                if (response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status304NotModified &&
                    snapshot != await SnapshotAsync(dataSource, token))
                {
                    response.Clear();
                    context.Items.Remove(typeof(CanonicalOutputCache));
                    await next(context);
                    return;
                }
                buffer.Position = 0;
                await buffer.CopyToAsync(client, token);
            });
            branch.UseOutputCache();
        });
    }

    private static async Task<string?> SnapshotAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var query = dataSource.CreateCommand("""
            SELECT concat_ws('|', current_database(), extract(epoch FROM pg_postmaster_start_time()),
                current_date, pg_current_snapshot(), extract(epoch FROM valid_until))
            FROM read_model.publication_window
            WHERE NOT pg_is_in_recovery()
            """);
        query.CommandTimeout = 1;
        try
        {
            return await query.ExecuteScalarAsync(token) as string;
        }
        catch (NpgsqlException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }
}
