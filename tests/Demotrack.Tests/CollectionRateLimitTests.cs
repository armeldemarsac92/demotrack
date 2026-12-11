using System.Net;
using System.Net.Http.Headers;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class CollectionRateLimitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RespectsTheProviderRetryAfter(bool absolute)
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var delay = TimeSpan.FromMinutes(17);
        using var sender = new HttpMessageInvoker(new CollectionRateLimitHandler(new FixedClock(now))
        {
            InnerHandler = new ThrottledProvider(absolute
                ? new RetryConditionHeaderValue(now + delay)
                : new RetryConditionHeaderValue(delay))
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/livraison");

        var error = await Assert.ThrowsAsync<CollectionRateLimitedException>(() => sender.SendAsync(request, CancellationToken.None));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Equal(delay, error.Delay);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ThrottledProvider(RetryConditionHeaderValue retryAfter) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = retryAfter } });
    }
}
