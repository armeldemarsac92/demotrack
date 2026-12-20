using System.Net;

namespace Demotrack.Ingestion;

internal sealed class PublicationRateLimitedException(DateTimeOffset blockedUntil)
    : HttpRequestException("Collecte de publication différée.", null, HttpStatusCode.TooManyRequests)
{
    internal DateTimeOffset BlockedUntil { get; } = blockedUntil;

    internal static void ThrowIfLimited(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return;
        var now = DateTimeOffset.UtcNow;
        var retry = response.Headers.RetryAfter;
        var blockedUntil = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.FromMinutes(15));
        throw new PublicationRateLimitedException(blockedUntil > now ? blockedUntil.ToUniversalTime() : now.AddMinutes(15));
    }
}
