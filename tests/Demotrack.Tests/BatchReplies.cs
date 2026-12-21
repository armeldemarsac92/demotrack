using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;
using Xunit;

namespace Demotrack.Tests;

// Exercise the real transport and ledger. Only the provider and its clock are simulated.
internal class BatchReplies(Func<JsonElement, string?> answer) : HttpMessageHandler
{
    private readonly Dictionary<string, string> files = [];
    internal int Calls { get; private set; }
    internal int RemainingFiles => files.Count;
    internal bool RejectCreation { get; set; }
    internal int? InvalidLine { get; set; }
    internal Func<JsonElement, bool>? Expires { get; init; }
    internal bool ErrorsAvailable { get; set; } = true;
    internal HttpStatusCode Refusal { get; init; } = HttpStatusCode.Forbidden;

    internal BatchReplies(params string?[] answers) : this(Sequence(answers)) { }

    private static Func<JsonElement, string?> Sequence(string?[] answers)
    {
        var pending = new Queue<string?>(answers);
        return _ => pending.Dequeue();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/v1/files")
        {
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, part => part.Headers.ContentDisposition!.FileName is not null);
            var id = "input-" + Guid.NewGuid().ToString("N");
            files.Add(id, await file.ReadAsStringAsync(token));
            return Json(new { id });
        }
        if (request.Method == HttpMethod.Post && path == "/v1/batches")
        {
            var batch = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("/v1/responses", batch.GetProperty("endpoint").GetString());
            var input = batch.GetProperty("input_file_id").GetString()!;
            if (RejectCreation)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            if (InvalidLine is not null)
                return Json(new { id = "batch-" + input, input_file_id = input, status = "validating" });
            var output = "output-" + input;
            var lines = files[input].Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var replies = lines.Select(Reply).Reverse().ToArray();
            files.Add(output, string.Join("\n", replies.Where(reply => !reply.Expired).Select(reply => reply.Line)));
            var expired = replies.Where(reply => reply.Expired).Select(reply => reply.Line).ToArray();
            if (expired.Length > 0)
                files.Add("error-" + input, string.Join("\n", expired));
            return Json(new { id = "batch-" + input, input_file_id = input, status = "in_progress" });
        }
        if (request.Method == HttpMethod.Get && path.StartsWith("/v1/batches/batch-", StringComparison.Ordinal))
        {
            var input = path["/v1/batches/batch-".Length..];
            if (InvalidLine is { } line)
                return Json(new { id = "batch-" + input, input_file_id = input, status = "failed", errors = new { data = new[] { new { line } } } });
            var errors = files.ContainsKey("error-" + input) ? "error-" + input : null;
            return Json(new
            {
                id = "batch-" + input,
                input_file_id = input,
                status = errors is null ? "completed" : "expired",
                output_file_id = "output-" + input,
                error_file_id = errors
            });
        }
        if (request.Method == HttpMethod.Get && path.EndsWith("/content", StringComparison.Ordinal))
        {
            if (!ErrorsAvailable && path.StartsWith("/v1/files/error-", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage { Content = new StringContent(files[path.Split('/')[3]]) };
        }
        if (request.Method == HttpMethod.Delete && path.StartsWith("/v1/files/", StringComparison.Ordinal))
        {
            Assert.True(files.Remove(path.Split('/')[3]));
            return Json(new { deleted = true });
        }
        throw new InvalidOperationException($"Unexpected provider request {request.Method} {path}");

        static HttpResponseMessage Json(object value) => new() { Content = JsonContent.Create(value) };
    }

    protected virtual string? Answer(JsonElement body) => answer(body);

    private (string Line, bool Expired) Reply(string line)
    {
        var request = JsonElement.Parse(line);
        Assert.Equal("/v1/responses", request.GetProperty("url").GetString());
        Assert.Equal("POST", request.GetProperty("method").GetString());
        var id = request.GetProperty("custom_id").GetString();
        var body = request.GetProperty("body");
        Assert.Equal(LunaResponses.Model, body.GetProperty("model").GetString());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.False(body.TryGetProperty("service_tier", out _));
        Calls++;
        if (Expires?.Invoke(body) == true)
            return (JsonSerializer.Serialize(new { custom_id = id, response = (object?)null, error = new { code = "batch_expired" } }), true);
        var text = Answer(body);
        var response = new
        {
            status_code = text is null ? (int)Refusal : 200,
            body = new
            {
                model = LunaResponses.Model,
                status = "completed",
                output = new[] { new { type = "message", role = "assistant", status = "completed", content = new[] { new { type = "output_text", text } } } },
                usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0, cache_write_tokens = 0 }, output_tokens = 32 }
            }
        };
        return (JsonSerializer.Serialize(new { custom_id = id, response }), false);
    }

    internal static async Task<T> CompleteAsync<T>(NpgsqlDataSource database, LunaResponses client,
        DocumentBatchSource source, Func<Task<T>> resume)
    {
        var result = await resume();
        while (await DrainAsync(database, client, source))
            result = await resume();
        return result;
    }

    internal static async Task<bool> DrainAsync(NpgsqlDataSource database, LunaResponses client, params DocumentBatchSource[] sources)
    {
        var batches = new DocumentBatches(database, client, sources.ToDictionary(s => s.Source), null);
        await using var db = database.CreateConnection();
        var processed = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            WITH due AS (
                UPDATE knowledge.document_analysis_remote_batch SET next_check_at = clock_timestamp()
                WHERE project_id = @Destination AND phase <> 'done' RETURNING id
            )
            SELECT EXISTS (SELECT FROM due) OR EXISTS (
                SELECT FROM knowledge.document_analysis_attempt
                WHERE batch_project_id = @Destination AND remote_batch_id IS NULL AND status = 'submission_started')
            """, new { client.Destination }, cancellationToken: timeout.Token)))
        {
            await batches.ProcessAsync(timeout.Token);
            processed = true;
        }
        return processed;
    }
}
