using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityResponsesReply(HttpStatusCode StatusCode, string Json, TimeSpan? RetryAfter);

internal sealed record ResponsesDestination(string? Region, string? Project, string? Key)
{
    internal bool IsConfigured => Region is "Europe" or "Global" && Project?.StartsWith("proj_", StringComparison.Ordinal) == true;
    internal bool Europe => Region == "Europe";

    public override string ToString() => nameof(ResponsesDestination);
}

internal sealed class MobilityResponsesClient(IHttpClientFactory clients, MobilityReadingPilot pilot, TimeProvider clock)
{
    public const string ClientName = "mobility-openai-responses";
    public const string Model = "gpt-6.2-sol";
    public const string TerraModel = "gpt-6.1-terra";
    private const int MaxOutputTokens = 8000;
    private const int MaxResponseBytes = 256 * 1024;
    private const int MaxRequestBytes = 64 * 1024;
    private const int InputFramingAllowance = 8192;
    internal const decimal BatchRate = 0.5m;

    internal string BatchPricingVersion => pilot.EuropeanRegion ? "sol-batch-eu-2026-12-12" : "sol-batch-2026-12-12";

    internal OpenAiRequest ForBatch(OpenAiRequest request) =>
        request with { MaximumCostUsd = request.MaximumCostUsd * BatchRate, PricingVersion = BatchPricingVersion };

    public OpenAiRequest? Prepare(string input, IReadOnlyList<PositionTypeOption> types) =>
        PrepareDocument(MobilityDocumentReading.Instructions, MobilityDocumentReading.BuildProviderInput(input, types),
            "mobility_observations", MobilityDocumentReading.BuildSchema(types),
            "Haute Autorité pour la transparence de la vie publique",
            $"Droits de reproduction réservés et strictement limités ({EthicsConnector.TermsUrl}).");

    internal ResponsesDestination CaptureDestination() => new(pilot.Region, pilot.ProjectId, pilot.ApiKey);

    public OpenAiRequest? PrepareDocument(string instructions, string input, string schemaName, object schema,
        string source, string reproduction, JsonSerializerOptions? options = null, string model = Model,
        ResponsesDestination? destination = null)
    {
        var pricing = StandardPricing(model);
        var europe = destination?.Europe ?? pilot.EuropeanRegion;
        var json = JsonSerializer.Serialize(new
        {
            model,
            instructions,
            input,
            store = false,
            background = false,
            max_output_tokens = MaxOutputTokens,
            reasoning = new { effort = "high" },
            service_tier = "default",
            truncation = "disabled",
            prompt_cache_options = new { mode = "explicit" },
            metadata = new { source, reproduction },
            text = new
            {
                format = new
                {
                    type = "json_schema",
                    name = schemaName,
                    strict = true,
                    schema
                }
            }
        }, options);
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxRequestBytes)
            return null;

        // The serialized envelope overcounts UTF-8 bytes visible to the tokenizer. Reserve extra framing and
        // the most expensive short-context input rate even without a cache breakpoint.
        var maximum = ((bytes + InputFramingAllowance) * pricing.CacheWrite + MaxOutputTokens * pricing.Output) / 1_000_000;
        return new OpenAiRequest(json, maximum * RegionalMultiplier(europe),
            $"{pricing.Name}-standard{(europe ? "-eu" : "")}-2026-12-12");
    }

    public async Task<MobilityResponsesReply> CreateAsync(Guid attemptId, string json, CancellationToken token,
        ResponsesDestination? destination = null)
    {
        destination ??= CaptureDestination();
        var host = destination.Europe ? "eu.api.openai.com" : "api.openai.com";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", destination.Key);
        request.Headers.Add("OpenAI-Project", destination.Project);
        request.Headers.Add("X-Client-Request-Id", attemptId.ToString("N"));
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var client = clients.CreateClient(ClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, token);
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - clock.GetUtcNow();
        return new MobilityResponsesReply(response.StatusCode, await response.Content.ReadAsStringAsync(token), delay);
    }

    public decimal? Cost(JsonElement usage, string model = Model, ResponsesDestination? destination = null)
    {
        if (!TryCount(usage, "input_tokens", out var input) || !TryCount(usage, "output_tokens", out var output) ||
            input > MaxRequestBytes + InputFramingAllowance || output > MaxOutputTokens ||
            !usage.TryGetProperty("input_tokens_details", out var details) ||
            !TryCount(details, "cached_tokens", out var cached) ||
            !TryCount(details, "cache_write_tokens", out var written, optional: true) || cached + (long)written > input)
            return null;

        var pricing = StandardPricing(model);
        return RegionalMultiplier(destination?.Europe ?? pilot.EuropeanRegion) * ((input - cached - written) * pricing.Input + cached * pricing.CachedInput +
            written * pricing.CacheWrite + output * pricing.Output) / 1_000_000;
    }

    private static decimal RegionalMultiplier(bool europe) => europe ? 1.10m : 1m;

    private static (string Name, decimal Input, decimal CachedInput, decimal CacheWrite, decimal Output)
        StandardPricing(string model) => model switch
        {
            Model => ("sol", 2m, 0.10m, 2.50m, 10m),
            TerraModel => ("terra", 1m, 0.05m, 1.25m, 5m),
            _ => throw new ArgumentOutOfRangeException(nameof(model))
        };

    private static bool TryCount(JsonElement element, string property, out int value, bool optional = false)
    {
        value = 0;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        return element.TryGetProperty(property, out var item)
            ? item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value) && value >= 0
            : optional;
    }
}
