using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

// A notice, a mandate and a filing may read the same remote collection.
// Check its cooldown at the HTTP boundary, including additional requests
// inside a single reading. Preserve the response for the adapter.
internal sealed class PublicationCooldown(NpgsqlDataSource dataSource, TimeProvider clock) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri is not { IsAbsoluteUri: true } url ||
            SourceCatalog.PublicationProvider(url) is not { } provider)
            return await base.SendAsync(request, token);

        await using var db = dataSource.CreateConnection();
        await using var collection = new ProviderCollection(db, provider);
        await collection.CheckAsync(clock.GetUtcNow(), token);

        var response = await base.SendAsync(request, token);
        try
        {
            if (PublicationRateLimitedException.FromResponse(response, clock) is { } limit)
                await collection.DeferAsync(limit.BlockedUntil, limit.StatusCode);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
