using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class LunaResponsesTests
{
    [Fact]
    public void PreparesPlainTextExtractionAndReservesTheFullModelAllowance()
    {
        using var client = new HttpClient();
        const string instructions = "Extraire les faits explicites et leurs citations.";
        const string input = """{"page":1,"text":"Un exemple."}""";
        var global = new LunaResponses(client, "test", "proj_test", europe: false).Prepare(instructions, input);
        var europe = new LunaResponses(client, "test", "proj_test", europe: true).Prepare(instructions, input);

        using var json = JsonDocument.Parse(global.Json);
        var payload = json.RootElement;
        Assert.Equal("gpt-6-luna", payload.GetProperty("model").GetString());
        Assert.Equal(instructions, payload.GetProperty("instructions").GetString());
        Assert.Equal(input, payload.GetProperty("input").GetString());
        Assert.False(payload.GetProperty("store").GetBoolean());
        Assert.Equal("default", payload.GetProperty("service_tier").GetString());
        Assert.Equal("disabled", payload.GetProperty("truncation").GetString());
        Assert.Equal("explicit", payload.GetProperty("prompt_cache_options").GetProperty("mode").GetString());
        Assert.Equal(7, payload.EnumerateObject().Count());
        Assert.Single(payload.GetProperty("prompt_cache_options").EnumerateObject());
        Assert.Equal(0.3265m, global.MaximumCostUsd);
        Assert.Equal(0.35915m, europe.MaximumCostUsd);
        Assert.NotEqual(global.PricingVersion, europe.PricingVersion);
        Assert.Equal(global.Json, europe.Json);
    }

    [Fact]
    public void KeepsTheSourceAndReproductionTermsOutsideTheModelInput()
    {
        using var client = new HttpClient();
        var luna = new LunaResponses(client, "test", "proj_test", europe: false);
        var notice = new DocumentNotice("Éditeur", "Reproduction limitée");
        using var json = JsonDocument.Parse(luna.Prepare("Consigne", "Extrait", notice).Json);
        var metadata = json.RootElement.GetProperty("metadata");
        Assert.Equal(notice.Source, metadata.GetProperty("source").GetString());
        Assert.Equal(notice.Reproduction, metadata.GetProperty("reproduction").GetString());
        Assert.Equal("Extrait", json.RootElement.GetProperty("input").GetString());
    }

    [Fact]
    public void PricesTheWholeRequestAtTheApplicableRegionAndContextRates()
    {
        using var client = new HttpClient();
        var global = new LunaResponses(client, "test", "proj_test", europe: false);
        var europe = new LunaResponses(client, "test", "proj_test", europe: true);
        using var shortContext = JsonDocument.Parse("""
            {
                "input_tokens":272000,"input_tokens_details":{"cached_tokens":1000,"cache_write_tokens":2000},
                "output_tokens":3000,"output_tokens_details":{"reasoning_tokens":2500}
            }
            """);
        using var longContext = JsonDocument.Parse("""
            {
                "input_tokens":272001,"input_tokens_details":{"cached_tokens":1000,"cache_write_tokens":2000},
                "output_tokens":3000,"output_tokens_details":{"reasoning_tokens":2500}
            }
            """);

        Assert.Equal(0.02866m, global.Cost(shortContext.RootElement));
        Assert.Equal(0.06222722m, europe.Cost(longContext.RootElement));
    }

    [Theory]
    [InlineData("""{"input_tokens":10,"output_tokens":0}""")]
    [InlineData("""{"input_tokens":10,"input_tokens_details":{"cached_tokens":8,"cache_write_tokens":4},"output_tokens":2}""")]
    public void HoldsTheReservationWhenUsageCannotBePriced(string usageJson)
    {
        using var client = new HttpClient();
        var luna = new LunaResponses(client, "test", "proj_test", europe: false);
        using var usage = JsonDocument.Parse(usageJson);

        Assert.Null(luna.Cost(usage.RootElement));
    }
}
