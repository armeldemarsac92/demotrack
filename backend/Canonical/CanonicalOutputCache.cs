using Microsoft.AspNetCore.OutputCaching;
using Npgsql;
using StackExchange.Redis;

namespace Demotrack.Canonical;

internal sealed class CanonicalOutputCache(NpgsqlDataSource dataSource) : IOutputCachePolicy
{
    public const string Policy = "public-canonical";
    private static readonly string ApplicationVersion = typeof(CanonicalOutputCache).Assembly.ManifestModule.ModuleVersionId.ToString("N");
    private readonly bool singlePostgresHost = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Host is { } host &&
        !host.Contains(',');

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var redis = configuration.GetConnectionString("Redis");
        if (string.IsNullOrWhiteSpace(redis))
            return;

        services.AddStackExchangeRedisOutputCache(options =>
        {
            options.ConfigurationOptions = ConfigurationOptions.Parse(redis);
            options.ConfigurationOptions.BacklogPolicy = BacklogPolicy.FailFast;
            options.ConfigurationOptions.AbortOnConnectFail = false;
            options.InstanceName = "demotrack:";
        });
        services.AddSingleton<CanonicalOutputCache>();
        services.AddOutputCache(options => options.AddPolicy(Policy,
            builder => builder.AddPolicy<CanonicalOutputCache>().Expire(TimeSpan.FromSeconds(30))));
    }

    public async ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken token)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        if (!context.AllowCacheLookup)
            return;

        // The framework sorts repeated query values in cache keys. Minimal API binding can preserve their order.
        // The read and the snapshot must also use the same PostgreSQL writer.
        var snapshot = singlePostgresHost && context.HttpContext.Request.Query.All(parameter => parameter.Value.Count <= 1)
            ? await ReadSnapshotAsync(token) : null;
        if (snapshot is null)
        {
            context.AllowCacheLookup = false;
            context.AllowCacheStorage = false;
            return;
        }

        context.CacheVaryByRules.VaryByValues["database"] = snapshot;
        context.CacheVaryByRules.VaryByValues["application"] = ApplicationVersion;
    }

    private async Task<string?> ReadSnapshotAsync(CancellationToken token)
    {
        // A cache hit must use the current committed view, including withdrawals that never publish a new edition.
        // Parliamentary proofs also expire on their own, without a change to the PostgreSQL snapshot.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await using var query = dataSource.CreateCommand("""
                SELECT concat_ws('|', current_database(), extract(epoch FROM pg_postmaster_start_time()),
                    current_date, pg_current_snapshot(), (
                        SELECT min(valid_until) FROM ingestion.hatvp_parliament_reference
                        WHERE valid_until > transaction_timestamp()
                    ))
                WHERE NOT pg_is_in_recovery()
                """);
            return await query.ExecuteScalarAsync(deadline.Token) as string;
        }
        catch (NpgsqlException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken token) => ValueTask.CompletedTask;

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken token) => ValueTask.CompletedTask;
}
