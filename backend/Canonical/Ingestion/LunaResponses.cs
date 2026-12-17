using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Demotrack.Canonical.Ingestion;

internal sealed record DocumentNotice(string Source, string Reproduction);

internal sealed partial class LunaResponses(HttpClient client, string key, string project, bool europe)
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

    private HttpClient Client => client;
    internal string BatchPricingVersion => europe ? "luna-batch-eu-2026-12-16" : "luna-batch-2026-12-16";
    private const decimal BatchRate = 0.5m;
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

    internal OpenAiRequest Prepare(string instructions, string input, DocumentNotice? notice = null, bool batch = false)
    {
        var json = JsonSerializer.Serialize(new
        {
            model = Model,
            instructions,
            input,
            store = false,
            service_tier = batch ? null : "default",
            truncation = "disabled",
            prompt_cache_options = new { mode = "explicit" },
            metadata = notice
        }, Wire);

        // Reserve the provider's full context and output allowance at the highest applicable rates.
        var maximum = Price(MaximumInputTokens, MaximumOutputTokens, cached: 0, written: MaximumInputTokens);
        if (batch)
            return new OpenAiRequest(json, maximum * BatchRate, BatchPricingVersion, Destination);
        return new OpenAiRequest(json, maximum, europe ? "luna-standard-eu-2026-12-14" : "luna-standard-2026-12-14");
    }

    internal static (string Outcome, DateTimeOffset? RetryAt)? Refusal(HttpStatusCode? code, DateTimeOffset? retryAt = null)
    {
        var accessRetry = DateTimeOffset.UtcNow.AddMinutes(5);
        return code switch
        {
            HttpStatusCode.TooManyRequests => ("rate-limited", retryAt ?? DateTimeOffset.UtcNow.AddMinutes(1)),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ("openai-rejected", retryAt > accessRetry ? retryAt : accessRetry),
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotFound => ("openai-rejected", null),
            _ => null
        };
    }

    internal async Task<string?> SubmitAsync(EnrichmentClaim claim, DocumentAnalysisAttempt attempt,
        DocumentAnalysisStore store, CancellationToken token)
    {
        if (attempt.Status != "submission_started" || attempt.RequestJson is not { } json)
            throw new InvalidOperationException("The OpenAI Responses attempt must be reserved before submission.");

        using var request = Request(HttpMethod.Post, "/v1/responses", attempt.Id);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        string body;
        try
        {
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var retry = response.Headers.RetryAfter;
            if (Refusal(response.StatusCode, retry?.Date ?? DateTimeOffset.UtcNow + retry?.Delta) is { } refusal)
            {
                await store.RejectAsync(claim, attempt.Id, refusal.Outcome, refusal.RetryAt, token);
                return refusal.Outcome;
            }
            response.EnsureSuccessStatusCode();
            body = await response.Content.ReadAsStringAsync(token);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw new HttpRequestException("The OpenAI Responses outcome is unknown.", null,
                (error as HttpRequestException)?.StatusCode);
        }

        await RecordAsync(store, attempt.Id, body, false, token);
        return null;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, Guid requestId)
    {
        var host = europe ? "eu.api.openai.com" : "api.openai.com";
        var request = new HttpRequestMessage(method, $"https://{host}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add("OpenAI-Project", project);
        request.Headers.Add("X-Client-Request-Id", requestId.ToString("N"));
        return request;
    }

    internal Task RecordAsync(DocumentAnalysisStore store, Guid attemptId, string body, bool batch, CancellationToken token)
    {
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
                    cost = Cost(usage) * (batch ? BatchRate : 1m);
                }
                if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    remoteId = id.GetString();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // Preserve a malformed envelope even when its accounting metadata is unavailable.
        }

        return store.RecordResponseAsync(attemptId, body, remoteId, usageJson, cost, token);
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
