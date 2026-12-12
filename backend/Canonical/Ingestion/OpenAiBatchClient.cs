using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OpenAiBatchState(string Id, string Status, string InputFileId, string? OutputFileId,
    string? ErrorFileId);

internal sealed class OpenAiBatchClient(IHttpClientFactory clients, MobilityReadingPilot pilot)
{
    private const int FileRetentionSeconds = 3 * 24 * 60 * 60;
    private const int ClockSkewSeconds = 5 * 60;
    private const int MaxMetadataBytes = 256 * 1024;
    private const int MaxFileBytes = 64 * 1024 * 1024;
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
        using var reply = await SendJsonAsync(request, token);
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
        var state = await SendBatchAsync(request, token);
        if (state.InputFileId != inputFileId)
            throw new InvalidDataException("OpenAI returned a different batch input file ID.");
        return state;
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

    public Task<OpenAiBatchState?> FindAsync(Guid localId, string inputFileId, DateTimeOffset submittedAfter,
        CancellationToken token)
    {
        var local = localId.ToString("N");
        var expectedInput = ResourceId(inputFileId);
        // The Batch list API does not specify a creation-time sort order.
        return FindResourceAsync<OpenAiBatchState>("/v1/batches?limit=20", submittedAfter, newestFirst: false, batch =>
        {
            if (!batch.TryGetProperty("metadata", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
                !metadata.TryGetProperty(LocalBatchMetadata, out var value) || DocumentResponsesRun.ReadString(value) != local)
                return null;

            var state = ParseBatch(batch);
            if (state.InputFileId != expectedInput)
                throw new InvalidDataException("OpenAI returned a different batch input file ID.");
            return state;
        }, token);
    }

    public Task<string?> FindInputAsync(Guid localId, DateTimeOffset submittedAfter, CancellationToken token)
    {
        var fileName = InputFileName(localId);
        return FindResourceAsync<string>("/v1/files?purpose=batch&order=desc&limit=100", submittedAfter, newestFirst: true,
            file => file.TryGetProperty("filename", out var value) && DocumentResponsesRun.ReadString(value) == fileName
                ? RequiredId(file, "id")
                : null, token);
    }

    public async Task<byte[]> ReadFileAsync(string id, CancellationToken token)
    {
        using var request = Request(HttpMethod.Get, $"/v1/files/{ResourceId(id)}/content", Guid.NewGuid());
        return await SendAsync(request, async (content, readToken) =>
        {
            await BufferAsync(content, MaxFileBytes, readToken);
            return await content.ReadAsByteArrayAsync(readToken);
        }, token);
    }

    public async Task<bool> DeleteFileAsync(string id, CancellationToken token)
    {
        using var request = Request(HttpMethod.Delete, $"/v1/files/{ResourceId(id)}", Guid.NewGuid());
        return await SendAsync(request, (_, _) => Task.FromResult(true), token, acceptNotFound: true);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, Guid requestId)
    {
        var host = pilot.EuropeanRegion ? "eu.api.openai.com" : "api.openai.com";
        var request = new HttpRequestMessage(method, $"https://{host}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pilot.ApiKey);
        request.Headers.Add("OpenAI-Project", pilot.ProjectId);
        request.Headers.Add("X-Client-Request-Id", requestId.ToString("N"));
        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, Func<HttpContent, CancellationToken, Task<T>> read,
        CancellationToken token, bool acceptNotFound = false)
    {
        using var client = clients.CreateClient(MobilityResponsesClient.ClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(client.Timeout);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode && !(acceptNotFound && response.StatusCode == HttpStatusCode.NotFound))
            throw new HttpRequestException("OpenAI Batch request failed.", null, response.StatusCode);
        return await read(response.Content, timeout.Token);
    }

    private async Task<OpenAiBatchState> SendBatchAsync(HttpRequestMessage request, CancellationToken token,
        string? expectedId = null)
    {
        using var reply = await SendJsonAsync(request, token);
        var state = ParseBatch(reply.RootElement);
        if (expectedId is not null && state.Id != expectedId)
            throw new InvalidDataException("OpenAI returned a different batch ID.");
        return state;
    }

    private static OpenAiBatchState ParseBatch(JsonElement batch)
    {
        var id = RequiredId(batch, "id");
        var status = batch.TryGetProperty("status", out var value) ? DocumentResponsesRun.ReadString(value) : null;
        if (status is not ("validating" or "failed" or "in_progress" or "finalizing" or "completed" or "expired"
            or "cancelling" or "cancelled"))
            throw new InvalidDataException("OpenAI returned an invalid batch status.");
        return new OpenAiBatchState(id, status, RequiredId(batch, "input_file_id"),
            OptionalId(batch, "output_file_id"), OptionalId(batch, "error_file_id"));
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
            using var reply = await SendJsonAsync(request, token);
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

    private Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken token) =>
        SendAsync(request, async (content, readToken) =>
        {
            await BufferAsync(content, MaxMetadataBytes, readToken);
            using var stream = await content.ReadAsStreamAsync(readToken);
            try
            {
                return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowDuplicateProperties = false }, readToken);
            }
            catch (JsonException)
            {
                throw new InvalidDataException("OpenAI returned invalid Batch JSON.");
            }
        }, token);

    private static async Task BufferAsync(HttpContent content, int maximumBytes, CancellationToken token)
    {
        try
        {
            await content.LoadIntoBufferAsync(maximumBytes, token);
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException("OpenAI Batch response exceeded its size limit.");
        }
    }

    private static string RequiredId(JsonElement body, string property) => OptionalId(body, property)
        ?? throw new InvalidDataException($"OpenAI omitted the {property} resource ID.");

    private static string? OptionalId(JsonElement body, string property)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("OpenAI returned a Batch response that was not a JSON object.");
        if (!body.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        var id = DocumentResponsesRun.ReadString(value);
        return IsResourceId(id) ? id : throw new InvalidDataException($"OpenAI returned an invalid {property} resource ID.");
    }

    private static string ResourceId(string id) => IsResourceId(id) ? id
        : throw new ArgumentException("Invalid OpenAI resource ID.", nameof(id));

    private static string InputFileName(Guid localId) => $"{localId:N}.jsonl";

    private static bool IsResourceId(string? id) => id is { Length: > 0 and <= 256 }
        && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
