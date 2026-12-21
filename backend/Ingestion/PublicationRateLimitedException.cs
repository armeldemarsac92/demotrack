using System.Net;

namespace Demotrack.Ingestion;

internal sealed class PublicationRateLimitedException(DateTimeOffset blockedUntil,
    HttpStatusCode status = HttpStatusCode.TooManyRequests)
    : HttpRequestException("Collecte de publication différée.", null, status)
{
    internal DateTimeOffset BlockedUntil { get; } = blockedUntil;

    internal static void ThrowIfLimited(HttpResponseMessage response, TimeProvider? clock = null)
    {
        if (response.IsSuccessStatusCode)
            return;

        var retry = response.Headers.RetryAfter;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var until = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.Zero);
        if (until > now)
            throw new PublicationRateLimitedException(until.ToUniversalTime(), response.StatusCode);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new PublicationRateLimitedException(now.AddMinutes(15));
    }
}
