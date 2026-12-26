using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Demotrack.Core.Llm;

// OpenAI, par lots seulement.
internal sealed class OpenAi(HttpClient client, string key, string project, bool europe) : IBatchProvider
{
    // Dollars par million de jetons, au tarif des lots : la moitié du tarif direct. L'hébergement en Europe coûte 10 % de plus.
    private const decimal InputPrice = 0.05m;
    private const decimal CachedPrice = 0.005m;
    private const decimal CacheWritePrice = 0.0625m;
    private const decimal OutputPrice = 0.25m;
    private const int LongText = 272_000;
    private const int FileLifetime = 3 * 24 * 60 * 60;

    public string Model => "gpt-6-luna";

    // Sans clé, ou avec le jeu d'exemple, aucun envoi n'est possible.
    internal static OpenAi? Create(HttpClient client, IConfiguration configuration) =>
        configuration["OPENAI_API_KEY"] is { Length: > 0 } key && configuration["Demotrack:OpenAi:Project"] is { Length: > 0 } project
            && configuration["Demotrack:Sample"] is not { Length: > 0 }
            ? new(client, key, project, configuration["Demotrack:OpenAi:Region"] != "Global") : null;

    // Un jeton couvre au moins un octet. Au-delà de cette taille, le tarif change : aucun texte n'en approche.
    public decimal Bound(Question question)
    {
        var bytes = Encoding.UTF8.GetByteCount(Body(question));
        return bytes <= LongText ? Price(bytes, 0, 0, question.MaxOutputTokens, dearest: true)
            : throw new ArgumentException($"Texte trop long pour le LLM : {bytes} octets.");
    }

    public async Task SubmitAsync(Guid lot, IReadOnlyDictionary<string, Question> questions, CancellationToken token)
    {
        var lines = string.Join('\n', questions.Select(q => $$"""{"custom_id":{{JsonSerializer.Serialize(q.Key)}},"method":"POST","url":"/v1/responses","body":{{Body(q.Value)}}}"""));
        using var form = new MultipartFormDataContent
        {
            { new StringContent("batch"), "purpose" },
            { new StringContent("created_at"), "expires_after[anchor]" },
            { new StringContent(FileLifetime.ToString()), "expires_after[seconds]" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(lines)), "file", $"{lot:N}.jsonl" }
        };
        using var file = await SendAsync(HttpMethod.Post, "files", form, token);
        using var created = await SendAsync(HttpMethod.Post, "batches", JsonContent.Create(new
        {
            input_file_id = file.RootElement.GetProperty("id").GetString(), endpoint = "/v1/responses", completion_window = "24h",
            metadata = new { lot = lot.ToString("N") }, output_expires_after = new { anchor = "created_at", seconds = FileLifetime }
        }), token);
    }

    public async Task<Lot?> FindAsync(Guid lot, CancellationToken token)
    {
        for (string? after = null; ;)
        {
            using var page = await SendAsync(HttpMethod.Get, $"batches?limit=100{(after is null ? "" : $"&after={after}")}", null, token);
            foreach (var batch in page.RootElement.GetProperty("data").EnumerateArray())
            {
                after = batch.GetProperty("id").GetString();
                if (batch.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                    && metadata.TryGetProperty("lot", out var found) && found.GetString() == lot.ToString("N"))
                    return await ReadAsync(batch, token);
            }
            if (!page.RootElement.GetProperty("has_more").GetBoolean())
                return null;
        }
    }

    private async Task<Lot> ReadAsync(JsonElement batch, CancellationToken token)
    {
        var status = batch.GetProperty("status").GetString();
        if (status is not ("completed" or "failed" or "expired" or "cancelled"))
            return new(false, []);
        var replies = new List<Reply>();
        if (Text(batch, "output_file_id") is { } output)
        {
            using var content = await RequestAsync(HttpMethod.Get, $"files/{output}/content", null, token);
            using var reader = new StreamReader(await content.Content.ReadAsStreamAsync(token));
            while (await reader.ReadLineAsync(token) is { } line)
                if (line.Length > 0 && Read(line) is { } reply)
                    replies.Add(reply);
        }
        return new(true, replies, status == "completed" ? null : $"Le lot {Text(batch, "id")} est terminé avec l'état « {status} ».");
    }

    // Une ligne refusée n'a ni réponse ni coût.
    private Reply? Read(string line)
    {
        using var json = JsonDocument.Parse(line);
        if (!json.RootElement.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object
            || response.GetProperty("status_code").GetInt32() != 200)
            return null;
        var body = response.GetProperty("body");
        var usage = body.GetProperty("usage");
        var details = usage.TryGetProperty("input_tokens_details", out var d) ? d : default;
        var text = string.Concat(body.GetProperty("output").EnumerateArray().Where(o => Text(o, "type") == "message")
            .SelectMany(o => o.GetProperty("content").EnumerateArray()).Select(c => Text(c, "text")));
        return new(json.RootElement.GetProperty("custom_id").GetString()!, IsJson(text) ? text : null,
            Price(Count(usage, "input_tokens"), Count(details, "cached_tokens"), Count(details, "cache_write_tokens"), Count(usage, "output_tokens")));
    }

    private static readonly JsonSerializerOptions NoNull = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private string Body(Question question) => JsonSerializer.Serialize(new
    {
        model = Model, instructions = question.Instructions, input = question.Input, store = false, max_output_tokens = question.MaxOutputTokens, reasoning = question.Effort is null ? null : new { effort = question.Effort },
        text = new { format = new { type = "json_schema", name = "reponse", strict = true, schema = JsonElement.Parse(question.Schema) } }
    }, NoNull);

    private decimal Price(int input, int cached, int written, int output, bool dearest = false) =>
        ((input - cached - written) * (dearest ? CacheWritePrice : InputPrice) + cached * CachedPrice + written * CacheWritePrice + output * OutputPrice)
        * (europe ? 1.10m : 1m) / 1_000_000;

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken token)
    {
        using var response = await RequestAsync(method, path, content, token);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    private async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, HttpContent? content, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, $"https://{(europe ? "eu.api.openai.com" : "api.openai.com")}/v1/{path}") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add("OpenAI-Project", project);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return response.EnsureSuccessStatusCode();
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Count(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
}
