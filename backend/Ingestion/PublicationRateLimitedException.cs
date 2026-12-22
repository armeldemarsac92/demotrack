using System.Net;

namespace Demotrack.Ingestion;

internal sealed class PublicationRateLimitedException(DateTimeOffset blockedUntil,
    HttpStatusCode status = HttpStatusCode.TooManyRequests)
    : HttpRequestException("Collecte de publication différée.", null, status)
{
    internal DateTimeOffset BlockedUntil { get; } = blockedUntil;

    internal static void ThrowIfLimited(HttpResponseMessage response, TimeProvider? clock = null)
    {
        if (FromResponse(response, clock ?? TimeProvider.System) is { } limit)
            throw limit;
    }

    internal static PublicationRateLimitedException? FromResponse(HttpResponseMessage response, TimeProvider clock)
    {
        if (response.IsSuccessStatusCode)
            return null;

        var retry = response.Headers.RetryAfter;
        var now = clock.GetUtcNow();
        var until = retry?.Date ?? now + (retry?.Delta ?? TimeSpan.Zero);
        if (until > now)
            return new(until.ToUniversalTime(), response.StatusCode);
        return response.StatusCode == HttpStatusCode.TooManyRequests ? new(now.AddMinutes(15)) : null;
    }
}
