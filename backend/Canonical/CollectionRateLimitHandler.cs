using System.Net;

namespace Demotrack.Canonical;

internal sealed class CollectionRateLimitedException(TimeSpan delay)
    : HttpRequestException("Le fournisseur a demandé de différer la collecte.", null, HttpStatusCode.TooManyRequests)
{
    public TimeSpan Delay { get; } = delay;
}

internal sealed class CollectionRateLimitHandler(TimeProvider clock) : DelegatingHandler
{
    internal static readonly TimeSpan DefaultDelay = TimeSpan.FromMinutes(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return response;

        var header = response.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date is { } date ? date - clock.GetUtcNow() : DefaultDelay);
        response.Dispose();
        throw new CollectionRateLimitedException(delay > TimeSpan.Zero ? delay : DefaultDelay);
    }
}
