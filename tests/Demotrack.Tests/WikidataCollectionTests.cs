using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Demotrack.Tests;

public sealed class WikidataCollectionTests
{
    [Fact]
    public async Task OversizedResponsesPreserveTheOtherSelectedEntities()
    {
        var entities = new Dictionary<string, string>
        {
            ["Q11"] = Entity("Q11", 140 * 1024),
            ["Q12"] = Entity("Q12", 140 * 1024),
            ["Q13"] = Entity("Q13", 300 * 1024),
            ["Q14"] = Entity("Q14", 0),
            ["Q15"] = Entity("Q15", 0)
        };
        using var provider = new EntityProvider(ids => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"success\":1,\"entities\":{" +
                string.Join(",", ids.Select(id => $"\"{id}\":{entities[id]}")) + "}}", Encoding.UTF8, "application/json")
        });
        var connector = new WikidataConnector(provider, new CollectionClock(provider), Configuration(entities.Keys.ToArray()));
        var selections = connector.Selections().Take(4).Reverse().ToArray();
        var (snapshots, errors) = await connector.ReadAsync(selections, default);

        Assert.Equal(["Q14|Q13|Q12|Q11", "Q14|Q13", "Q14", "Q13", "Q12|Q11", "Q12", "Q11"], provider.Calls);
        Assert.Contains("Q13", Assert.Single(errors).Message);
        Assert.Equal(["Q14", "Q12", "Q11"], snapshots.Select(snapshot => snapshot.Qid));
        foreach (var snapshot in snapshots)
        {
            Assert.Equal(10, snapshot.Revision);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entities[snapshot.Qid]))),
                snapshot.Document.Sha256);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(provider.Calls.IndexOf(snapshot.Qid)).ToString("O"),
                snapshot.Document.CollectedAt);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadAsync(default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedBatchYieldsAValidPartBeforeFailureOrCancellation(bool cancel)
    {
        using var provider = new EntityProvider(ids => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ids.Length > 1 ? new string('a', 300 * 1024) : ids[0] == "Q11"
                ? "{\"success\":1,\"entities\":{\"Q11\":" + Entity("Q11", 0) + "}}" : "{", Encoding.UTF8, "application/json")
        });
        var connector = new WikidataConnector(provider, TimeProvider.System, Configuration("Q11", "Q12"));
        using var stop = new CancellationTokenSource();
        await using var parts = connector.ReadBatchesAsync(connector.Selections(), stop.Token).GetAsyncEnumerator();

        Assert.True(await parts.MoveNextAsync());
        Assert.Equal("Q11", Assert.Single(parts.Current.Items).Qid);
        Assert.Equal(["Q11|Q12", "Q11"], provider.Calls);
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => parts.MoveNextAsync().AsTask());
            Assert.Equal(["Q11|Q12", "Q11"], provider.Calls);
            return;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => parts.MoveNextAsync().AsTask());
        Assert.Equal(["Q11|Q12", "Q11", "Q12"], provider.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task InvalidResponseOrRateLimitDoesNotSplitTheBatch(HttpStatusCode status)
    {
        using var provider = new EntityProvider(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent("{", Encoding.UTF8, "application/json"),
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) }
        });
        var connector = new WikidataConnector(provider, new CollectionClock(provider), Configuration("Q11", "Q12"));

        if (status == HttpStatusCode.OK)
            await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadAsync(connector.Selections(), default));
        else
        {
            var error = await Assert.ThrowsAsync<PublicationRateLimitedException>(() => connector.ReadAsync(connector.Selections(), default));
            Assert.Equal(status, error.StatusCode);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(61), error.BlockedUntil);
        }
        Assert.Equal("Q11|Q12", Assert.Single(provider.Calls));
    }

    private static string Entity(string qid, int padding) =>
        $"{{\"id\":\"{qid}\", \"lastrevid\":10,\"claims\":{{}},\"padding\":\"{new string('a', padding)}\"}}";

    private static IConfiguration Configuration(params string[] qids)
    {
        var values = new Dictionary<string, string?> { ["Wikidata:Enabled"] = "true" };
        for (var index = 0; index < qids.Length; index++)
        {
            values[$"Wikidata:Selections:{index}:BiographyId"] = qids[index];
            values[$"Wikidata:Selections:{index}:Qid"] = qids[index];
            values[$"Wikidata:Selections:{index}:BiographyUrl"] = $"https://example.test/{qids[index]}";
        }
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class EntityProvider(Func<string[], HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Calls { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var ids = Uri.UnescapeDataString(request.RequestUri!.Query.Split('&').Single(part => part.StartsWith("ids="))[4..]);
            Calls.Add(ids);
            var response = respond(ids.Split('|'));
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class CollectionClock(EntityProvider provider) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(provider.Calls.Count);
    }
}
