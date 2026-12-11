using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityResponsesRequest(string Json, decimal MaximumCostUsd, string PricingVersion);
internal sealed record MobilityResponsesReply(HttpStatusCode StatusCode, string Json, TimeSpan? RetryAfter);

internal sealed class MobilityResponsesClient(IHttpClientFactory clients, MobilityReadingPilot pilot, TimeProvider clock)
{
    public const string ClientName = "mobility-openai-responses";
    public const string Model = "gpt-6-luna";
    private const int MaxOutputTokens = 5000;
    private const int MaxExcerptOutputTokens = 8000;
    private const int MaxResponseBytes = 256 * 1024;
    private const int MaxRequestBytes = 64 * 1024;
    private const int InputFramingAllowance = 8192;

    public MobilityResponsesRequest? Prepare(string input, IReadOnlyList<PositionTypeOption> types, bool isExcerpt = false,
        bool calibrateRoleEvidence = false)
    {
        var maxOutputTokens = isExcerpt ? MaxExcerptOutputTokens : MaxOutputTokens;
        var instructions = (isExcerpt, calibrateRoleEvidence) switch
        {
            (true, true) => MobilityDocumentReading.RoleEvidenceInstructions,
            (true, false) => MobilityDocumentReading.ExcerptInstructions,
            _ => MobilityDocumentReading.Instructions
        };
        var json = JsonSerializer.Serialize(new
        {
            model = Model,
            instructions,
            input = MobilityDocumentReading.BuildProviderInput(input, types, isExcerpt),
            store = false,
            background = false,
            max_output_tokens = maxOutputTokens,
            reasoning = new { effort = "low" },
            service_tier = "default",
            truncation = "disabled",
            prompt_cache_options = new { mode = "explicit" },
            metadata = new
            {
                source = "Haute Autorité pour la transparence de la vie publique",
                reproduction = $"Droits de reproduction réservés et strictement limités ({EthicsConnector.TermsUrl})."
            },
            text = new
            {
                format = new
                {
                    type = "json_schema",
                    name = "mobility_observations",
                    strict = true,
                    schema = MobilityDocumentReading.BuildSchema(types, isExcerpt)
                }
            }
        });
        var bytes = Encoding.UTF8.GetByteCount(json);
        if (bytes > MaxRequestBytes)
            return null;

        // The serialized envelope overcounts UTF-8 bytes visible to the tokenizer. Reserve extra framing and
        // the most expensive short-context input rate even without a cache breakpoint.
        var maximum = ((bytes + InputFramingAllowance) * 0.125m + maxOutputTokens * 0.50m) / 1_000_000;
        return new MobilityResponsesRequest(json, maximum * RegionalMultiplier,
            pilot.EuropeanRegion ? "luna-standard-eu-2026-12-11" : "luna-standard-2026-12-11");
    }

    public async Task<MobilityResponsesReply> CreateAsync(Guid attemptId, string json, CancellationToken token)
    {
        var host = pilot.EuropeanRegion ? "eu.api.openai.com" : "api.openai.com";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pilot.ApiKey);
        request.Headers.Add("OpenAI-Project", pilot.ProjectId);
        request.Headers.Add("X-Client-Request-Id", attemptId.ToString("N"));
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var client = clients.CreateClient(ClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        await response.Content.LoadIntoBufferAsync(MaxResponseBytes, token);
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - clock.GetUtcNow();
        return new MobilityResponsesReply(response.StatusCode, await response.Content.ReadAsStringAsync(token), delay);
    }

    public decimal? Cost(JsonElement usage, bool isExcerpt = false)
    {
        if (!TryCount(usage, "input_tokens", out var input) || !TryCount(usage, "output_tokens", out var output) ||
            input > MaxRequestBytes + InputFramingAllowance || output > (isExcerpt ? MaxExcerptOutputTokens : MaxOutputTokens) ||
            !usage.TryGetProperty("input_tokens_details", out var details) ||
            !TryCount(details, "cached_tokens", out var cached) ||
            !TryCount(details, "cache_write_tokens", out var written, optional: true) || cached + (long)written > input)
            return null;

        return RegionalMultiplier * ((input - cached - written) * 0.10m + cached * 0.01m + written * 0.125m + output * 0.50m) / 1_000_000;
    }

    private decimal RegionalMultiplier => pilot.EuropeanRegion ? 1.10m : 1m;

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
