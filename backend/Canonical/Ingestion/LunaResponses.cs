using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Canonical.Ingestion;

internal sealed record DocumentNotice(string Source, string Reproduction);

internal sealed class LunaResponses(HttpClient client, string key, string project, bool europe)
{
    internal static LunaResponses? Create(HttpClient client, IConfiguration configuration)
    {
        var key = configuration["OPENAI_API_KEY"];
        var settings = configuration.GetSection("Canonical:DocumentAnalysis");
        var project = settings["ProjectId"];
        var region = settings["Region"];
        return !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(project) && region is "Europe" or "Global"
            ? new LunaResponses(client, key, project, region == "Europe") : null;
    }

    internal const string Model = "gpt-6-luna";
    internal string Destination => DocumentExtraction.Digest((europe ? "Europe:" : "Global:") + project);
    private const int MaximumOutputTokens = 128_000;
    private const int MaximumInputTokens = 1_050_000 - MaximumOutputTokens;
    private const int LongContextThreshold = 272_000;
    private const decimal InputPrice = 0.10m;
    private const decimal CachedInputPrice = 0.01m;
    private const decimal CacheWritePrice = 0.125m;
    private const decimal OutputPrice = 0.50m;

    private static readonly JsonSerializerOptions Wire = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal OpenAiRequest Prepare(string instructions, string input, DocumentNotice? notice = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            model = Model,
            instructions,
            input,
            store = false,
            service_tier = "default",
            truncation = "disabled",
            prompt_cache_options = new { mode = "explicit" },
            metadata = notice
        }, Wire);

        // Reserve the provider's full context and output allowance at the highest applicable rates.
        var maximum = Price(MaximumInputTokens, MaximumOutputTokens, cached: 0, written: MaximumInputTokens);
        return new OpenAiRequest(json, maximum, europe ? "luna-standard-eu-2026-12-14" : "luna-standard-2026-12-14");
    }

    internal async Task<string?> SubmitAsync(EnrichmentClaim claim, DocumentAnalysisAttempt attempt,
        DocumentAnalysisStore store, CancellationToken token)
    {
        if (attempt.Status != "submission_started" || attempt.RequestJson is not { } json)
            throw new InvalidOperationException("The OpenAI Responses attempt must be reserved before submission.");

        var host = europe ? "eu.api.openai.com" : "api.openai.com";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add("OpenAI-Project", project);
        request.Headers.Add("X-Client-Request-Id", attempt.Id.ToString("N"));
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        string body;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotFound)
            {
                var limited = response.StatusCode == HttpStatusCode.TooManyRequests;
                var outcome = limited ? "rate-limited" : "openai-rejected";
                var retry = response.Headers.RetryAfter;
                DateTimeOffset? next = limited ? retry?.Date ?? DateTimeOffset.UtcNow + (retry?.Delta ?? TimeSpan.FromMinutes(1)) : null;
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    next = DateTimeOffset.UtcNow.AddMinutes(5);
                await store.RejectAsync(claim, attempt.Id, outcome, next, token);
                return outcome;
            }
            response.EnsureSuccessStatusCode();
            body = await response.Content.ReadAsStringAsync(token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new HttpRequestException("The OpenAI Responses outcome is unknown.", null,
                (error as HttpRequestException)?.StatusCode);
        }

        string? remoteId = null;
        string? usageJson = null;
        decimal? cost = null;
        try
        {
            using var envelope = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = envelope.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    usageJson = usage.GetRawText();
                    cost = Cost(usage);
                }
                if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    remoteId = id.GetString();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // Preserve a malformed envelope even when its accounting metadata is unavailable.
        }

        await store.RecordResponseAsync(attempt.Id, body, remoteId, usageJson, cost, token);
        return null;
    }

    internal decimal? Cost(JsonElement usage)
    {
        if (!TryCount(usage, "input_tokens", out var input) || input > MaximumInputTokens ||
            !TryCount(usage, "output_tokens", out var output) || output > MaximumOutputTokens ||
            !usage.TryGetProperty("input_tokens_details", out var details) ||
            !TryCount(details, "cached_tokens", out var cached) ||
            !TryCount(details, "cache_write_tokens", out var written, optional: true) ||
            cached + (long)written > input)
            return null;

        return Price(input, output, cached, written);
    }

    private decimal Price(int input, int output, int cached, int written)
    {
        var inputCost = (input - cached - written) * InputPrice + cached * CachedInputPrice + written * CacheWritePrice;
        // The output token count already includes reasoning tokens.
        var outputCost = output * OutputPrice;
        if (input > LongContextThreshold)
        {
            inputCost *= 2m;
            outputCost *= 1.5m;
        }

        return (inputCost + outputCost) * (europe ? 1.10m : 1m) / 1_000_000;
    }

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
