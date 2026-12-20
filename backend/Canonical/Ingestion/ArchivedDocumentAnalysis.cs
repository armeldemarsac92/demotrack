using System.Text.Json;

namespace Demotrack.Canonical.Ingestion;

internal sealed record ArchivedDocumentAnalysis(Guid AttemptId, JsonElement Input, JsonElement Result)
{
    public override string ToString() => nameof(ArchivedDocumentAnalysis);

    internal static ArchivedDocumentAnalysis? Read(Guid attemptId, string model, string requestJson, string responseJson,
        bool singleItemArray = false)
    {
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            var request = JsonElement.Parse(requestJson, options);
            if (!HasValue(request, "model", model) || !request.TryGetProperty("input", out var body) ||
                ReadString(body) is not { } json || ReadCompletedText(responseJson) is not { } text)
                return null;
            var input = JsonElement.Parse(json, options);
            if (singleItemArray)
            {
                if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() != 1)
                    return null;
                input = input[0];
            }
            var result = JsonElement.Parse(text, options);
            return input.ValueKind == JsonValueKind.Object && result.ValueKind == JsonValueKind.Object
                ? new(attemptId, input, result) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? ReadCompletedText(string responseJson)
    {
        using var response = JsonDocument.Parse(responseJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = response.RootElement;
        if (!HasValue(root, "status", "completed") ||
            !root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
            return null;

        JsonElement text = default;
        foreach (var item in output.EnumerateArray())
        {
            if (!HasValue(item, "type", "message"))
                continue;
            if (!HasValue(item, "role", "assistant") || !HasValue(item, "status", "completed") ||
                !item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var part in content.EnumerateArray())
            {
                if (text.ValueKind != JsonValueKind.Undefined || !HasValue(part, "type", "output_text") ||
                    !part.TryGetProperty("text", out text) || text.ValueKind != JsonValueKind.String)
                    return null;
            }
        }

        return ReadString(text);
    }

    internal static bool HasValue(JsonElement element, string property, string expected) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        ReadString(value) == expected;

    private static string? ReadString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
