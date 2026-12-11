using System.Net;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class ConceptDecisionsClientTests
{
    [Fact]
    public async Task SendsOneAnonymousPredicateToGlobalDecisions()
    {
        var prepared = PreparePair();
        var attemptId = Guid.NewGuid();
        var calls = 0;
        var client = new ConceptDecisionsClient(new StubClientFactory(async (request, token) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.openai.com/v1/decisions", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("proj_test", Assert.Single(request.Headers.GetValues("OpenAI-Project")));
            Assert.Equal(attemptId.ToString("N"), Assert.Single(request.Headers.GetValues("X-Client-Request-Id")));
            Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
            var sentJson = await request.Content!.ReadAsStringAsync(token);
            Assert.Equal(prepared.Json, sentJson);
            using var body = JsonDocument.Parse(sentJson);
            var root = body.RootElement;
            Assert.Equal("gpt-6-luna", root.GetProperty("model").GetString());
            Assert.Equal("explicit", root.GetProperty("prompt_cache_options").GetProperty("mode").GetString());
            Assert.False(root.TryGetProperty("store", out _));
            var message = Assert.Single(root.GetProperty("input").EnumerateArray());
            Assert.Equal("user", message.GetProperty("role").GetString());
            var content = Assert.Single(message.GetProperty("content").EnumerateArray());
            Assert.Equal("input_json", content.GetProperty("type").GetString());
            Assert.False(content.TryGetProperty("prompt_cache_breakpoint", out _));
            var data = content.GetProperty("data");
            Assert.Equal("Responsable des achats", data.GetProperty("left").GetProperty("label").GetString());
            Assert.Equal("Pilote la politique d’approvisionnement", data.GetProperty("right").GetProperty("scope").GetString());
            var question = Assert.Single(root.GetProperty("questions").EnumerateArray());
            Assert.Equal("predicate", question.GetProperty("type").GetString());
            Assert.Equal("same_professional_concept", question.GetProperty("name").GetString());
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            response.Headers.Add("x-request-id", "req_test");
            return response;
        }), TimeProvider.System);

        var reply = await client.CreateAsync(attemptId, prepared.Json, "test-token", "proj_test", CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        Assert.Equal("req_test", reply.ProviderRequestId);
        Assert.Equal("{}", reply.Json);
    }

    [Theory]
    [InlineData("predicate", "same_professional_concept", 0.73, false)]
    [InlineData("refusal", "same_professional_concept", null, true)]
    [InlineData("predicate", "different_question", null, false)]
    public void SeparatesTheNamedAnswerFromInputOnlyBilling(string type, string name, double? probability, bool refused)
    {
        using var response = JsonDocument.Parse($$"""
            {
              "model": "gpt-6-luna",
              "answers": [{ "type": "{{type}}", "name": "{{name}}", "probability": 0.73 }],
              "usage": {
                "input_tokens": 100,
                "input_tokens_details": { "cached_tokens": 20, "cache_write_tokens": 10 },
                "output_tokens": 5,
                "total_tokens": 105
              }
            }
            """);

        var answer = ConceptDecisionsClient.DecodeAnswer(response.RootElement);
        var usage = Assert.IsType<ConceptDecisionUsage>(ConceptDecisionsClient.DecodeUsage(response.RootElement));

        if (probability is null && !refused)
            Assert.Null(answer);
        else
            Assert.Equal(new ConceptDecisionResult((decimal?)probability, refused), answer);
        Assert.Equal(new ConceptDecisionUsage(100, 20, 10, 5, 0.00000845m), usage);
        Assert.True(usage.CostUsd <= PreparePair().MaximumCostUsd);
    }

    [Fact]
    public async Task RetainsTheRequestIdWhenTheResponseExceedsTheLimit()
    {
        var calls = 0;
        var client = new ConceptDecisionsClient(new StubClientFactory((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(new string('x', 32 * 1024 + 1))
            };
            response.Headers.Add("x-request-id", "req_large");
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(17));
            return Task.FromResult(response);
        }), TimeProvider.System);

        var reply = await client.CreateAsync(Guid.NewGuid(), PreparePair().Json, "test-token", "proj_test", CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(HttpStatusCode.TooManyRequests, reply.StatusCode);
        Assert.Equal("req_large", reply.ProviderRequestId);
        Assert.Equal(TimeSpan.FromSeconds(17), reply.RetryAfter);
        Assert.Null(reply.Json);
    }

    private static ConceptDecisionsRequest PreparePair() => Assert.IsType<ConceptDecisionsRequest>(
        ConceptDecisionsClient.Prepare(new("Responsable des achats", "Dirige les achats"),
            new("Responsable de l’approvisionnement", "Pilote la politique d’approvisionnement")));

    private sealed class StubClientFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ConceptDecisionsClient.ClientName, name);
            return new HttpClient(new StubHandler(send));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }
}
