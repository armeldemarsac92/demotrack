using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OpenAiBatchState(string Id, string Status, string InputFileId, string? OutputFileId,
    string? ErrorFileId, int[] ValidationErrors);

internal sealed class OpenAiBatchException(HttpStatusCode status, DateTimeOffset retryAt)
    : HttpRequestException("OpenAI Batch request failed.", null, status)
{
    internal DateTimeOffset RetryAt { get; } = retryAt;
}

internal sealed partial class LunaResponses
{
    private const int FileRetentionSeconds = 3 * 24 * 60 * 60;
    private const int ClockSkewSeconds = 5 * 60;
    private const string LocalBatchMetadata = "demotrack_batch_id";

    public async Task<string> UploadAsync(Guid localId, byte[] jsonl, CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, "/v1/files", localId);
        var form = new MultipartFormDataContent();
        request.Content = form;
        var file = new ByteArrayContent(jsonl);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/jsonl");
        form.Add(file, "file", InputFileName(localId));
        form.Add(new StringContent("batch"), "purpose");
        form.Add(new StringContent("created_at"), "expires_after[anchor]");
        form.Add(new StringContent(FileRetentionSeconds.ToString(CultureInfo.InvariantCulture)), "expires_after[seconds]");
        using var reply = await SendBatchJsonAsync(request, token);
        return RequiredId(reply.RootElement, "id");
    }

    public async Task<OpenAiBatchState> CreateAsync(Guid localId, string inputFileId, CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, "/v1/batches", localId);
        request.Content = JsonContent.Create(new
        {
            input_file_id = ResourceId(inputFileId),
            endpoint = "/v1/responses",
            completion_window = "24h",
            metadata = new Dictionary<string, string> { [LocalBatchMetadata] = localId.ToString("N") },
            output_expires_after = new { anchor = "created_at", seconds = FileRetentionSeconds }
        });
        return await SendBatchAsync(request, token);
    }

    public async Task<OpenAiBatchState> ReadAsync(string id, CancellationToken token)
    {
        using var request = Request(HttpMethod.Get, $"/v1/batches/{ResourceId(id)}", Guid.NewGuid());
        return await SendBatchAsync(request, token, id);
    }

    public async Task<OpenAiBatchState> CancelAsync(string id, CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, $"/v1/batches/{ResourceId(id)}/cancel", Guid.NewGuid());
        return await SendBatchAsync(request, token, id);
    }

    public Task<OpenAiBatchState?> FindAsync(Guid localId, DateTimeOffset submittedAfter,
        CancellationToken token)
    {
        var local = localId.ToString("N");
        // The Batch list API does not specify a creation-time sort order.
        return FindResourceAsync<OpenAiBatchState>("/v1/batches?limit=20", submittedAfter, newestFirst: false, batch =>
        {
            if (!batch.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
                BatchString(metadata, LocalBatchMetadata) != local)
                return null;

            return ParseBatch(batch);
        }, token);
    }

    public Task<string?> FindInputAsync(Guid localId, DateTimeOffset submittedAfter, CancellationToken token)
    {
        var fileName = InputFileName(localId);
        return FindResourceAsync<string>("/v1/files?purpose=batch&order=desc&limit=100", submittedAfter, newestFirst: true,
            file => BatchString(file, "filename") == fileName ? RequiredId(file, "id") : null, token);
    }

    public async IAsyncEnumerable<string> ReadFileAsync(string id, [EnumeratorCancellation] CancellationToken token)
    {
        using var timeout = TransferTimeout(token);
        token = timeout.Token;
        using var request = Request(HttpMethod.Get, $"/v1/files/{ResourceId(id)}/content", Guid.NewGuid());
        using var response = await SendBatchRequestAsync(request, token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: false);
        while (await reader.ReadLineAsync(token) is { } line)
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            yield return line;
        }
    }

    // A filename alone cannot identify the contents after a lost upload acknowledgement.
    internal async Task<bool> MatchesAsync(string id, string digest, CancellationToken token)
    {
        using var timeout = TransferTimeout(token);
        token = timeout.Token;
        using var request = Request(HttpMethod.Get, $"/v1/files/{ResourceId(id)}/content", Guid.NewGuid());
        using var response = await SendBatchRequestAsync(request, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)) == digest;
    }

    public async Task DeleteFileAsync(string id, CancellationToken token)
    {
        using var timeout = TransferTimeout(token);
        token = timeout.Token;
        using var request = Request(HttpMethod.Delete, $"/v1/files/{ResourceId(id)}", Guid.NewGuid());
        using var response = await SendBatchRequestAsync(request, token, acceptNotFound: true);
    }

    // Only the file and control transfers are timed. A model job runs remotely
    // and is polled independently until its results can be accounted for.
    private static CancellationTokenSource TransferTimeout(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        return timeout;
    }

    private async Task<HttpResponseMessage> SendBatchRequestAsync(HttpRequestMessage request, CancellationToken token,
        bool acceptNotFound = false)
    {
        HttpResponseMessage response;
        try
        {
            response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        catch (HttpRequestException error)
        {
            throw new HttpRequestException(error.HttpRequestError, "OpenAI Batch request failed.", null, error.StatusCode);
        }

        if (response.IsSuccessStatusCode || (acceptNotFound && response.StatusCode == HttpStatusCode.NotFound))
            return response;

        var status = response.StatusCode;
        var retry = response.Headers.RetryAfter;
        response.Dispose();
        var delay = status == HttpStatusCode.TooManyRequests ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);
        throw new OpenAiBatchException(status, retry?.Date?.ToUniversalTime() ?? DateTimeOffset.UtcNow + (retry?.Delta ?? delay));
    }

    private async Task<OpenAiBatchState> SendBatchAsync(HttpRequestMessage request, CancellationToken token,
        string? expectedId = null)
    {
        using var reply = await SendBatchJsonAsync(request, token);
        var state = ParseBatch(reply.RootElement);
        if (expectedId is not null && state.Id != expectedId)
            throw new InvalidDataException("OpenAI returned a different batch ID.");
        return state;
    }

    private static OpenAiBatchState ParseBatch(JsonElement batch)
    {
        var id = RequiredId(batch, "id");
        var status = BatchString(batch, "status");
        if (status is not ("validating" or "failed" or "in_progress" or "finalizing" or "completed" or "expired"
            or "cancelling" or "cancelled"))
            throw new InvalidDataException("OpenAI returned an invalid batch status.");
        var lines = batch.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object
            && errors.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
                .Select(e => e.TryGetProperty("line", out var n) && n.ValueKind == JsonValueKind.Number &&
                    n.TryGetInt32(out var position) ? position : 0).Where(i => i > 0).ToArray()
            : [];
        return new OpenAiBatchState(id, status, RequiredId(batch, "input_file_id"),
            OptionalId(batch, "output_file_id"), OptionalId(batch, "error_file_id"), lines);
    }

    private async Task<T?> FindResourceAsync<T>(string listPath, DateTimeOffset submittedAfter, bool newestFirst,
        Func<JsonElement, T?> match, CancellationToken token) where T : class
    {
        var earliest = submittedAfter.ToUnixTimeSeconds() - ClockSkewSeconds;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var path = after is null ? listPath : $"{listPath}&after={after}";
            using var request = Request(HttpMethod.Get, path, Guid.NewGuid());
            using var reply = await SendBatchJsonAsync(request, token);
            var page = reply.RootElement;
            if (page.ValueKind != JsonValueKind.Object ||
                !page.TryGetProperty("data", out var resources) || resources.ValueKind != JsonValueKind.Array ||
                !page.TryGetProperty("has_more", out var hasMore) ||
                hasMore.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("OpenAI returned an invalid resource list.");

            var olderPage = true;
            foreach (var resource in resources.EnumerateArray())
            {
                if (resource.ValueKind != JsonValueKind.Object || !resource.TryGetProperty("created_at", out var created) ||
                    created.ValueKind != JsonValueKind.Number || !created.TryGetInt64(out var createdAt))
                    throw new InvalidDataException("OpenAI returned a resource with an invalid creation time.");
                if (createdAt < earliest)
                    continue;

                olderPage = false;
                if (match(resource) is { } result)
                    return result;
            }

            if (!hasMore.GetBoolean())
                return null;
            var length = resources.GetArrayLength();
            if (length == 0)
                throw new InvalidDataException("OpenAI returned an empty resource page with more results.");
            if (newestFirst && olderPage)
                return null;

            after = OptionalId(page, "last_id") ?? RequiredId(resources[length - 1], "id");
            if (!cursors.Add(after))
                throw new InvalidDataException("OpenAI returned a repeated resource cursor.");
        }
    }

    private async Task<JsonDocument> SendBatchJsonAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var timeout = TransferTimeout(token);
        token = timeout.Token;
        using var response = await SendBatchRequestAsync(request, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowDuplicateProperties = false }, token);
    }

    private static string RequiredId(JsonElement body, string property) => OptionalId(body, property)
        ?? throw new InvalidDataException($"OpenAI omitted the {property} resource ID.");

    private static string? OptionalId(JsonElement body, string property)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("OpenAI returned a Batch response that was not a JSON object.");
        if (!body.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        var id = BatchString(body, property);
        return IsResourceId(id) ? id : throw new InvalidDataException($"OpenAI returned an invalid {property} resource ID.");
    }

    private static string? BatchString(JsonElement body, string property) =>
        body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string ResourceId(string id) => IsResourceId(id) ? id
        : throw new ArgumentException("Invalid OpenAI resource ID.", nameof(id));

    private static string InputFileName(Guid localId) => $"{localId:N}.jsonl";

    private static bool IsResourceId(string? id) => id is { Length: > 0 and <= 256 }
        && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
