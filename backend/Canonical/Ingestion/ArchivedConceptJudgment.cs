using System.Text.Json;

namespace Demotrack.Canonical.Ingestion;

// The old predicate and the Batch estimate are different measurements.
// Read the original receipt locally, without upgrading its score or issuing a new request.
internal sealed record ArchivedConceptJudgment(string LeftLabel, string LeftScope, string RightLabel, string RightScope,
    string Request, string RequestHash, string Response, decimal? Probability, bool Refused)
{
    internal const string ContractVersion = "function-concept-predicate-v1";
    internal const string PromptVersion = "same-professional-concept-v1";
    private const string Predicate = "same_professional_concept";

    internal bool Matches(string key)
    {
        if (DocumentExtraction.Digest(Request) != RequestHash)
            return false;

        try
        {
            var (pair, _) = ConceptDecisionStore.Normalize(new(new(LeftLabel, LeftScope), new(RightLabel, RightScope)));
            if (ConceptDecisionStore.Key(pair, ContractVersion, PromptVersion) != key)
                return false;

            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var request = JsonDocument.Parse(Request, options);
            using var response = JsonDocument.Parse(Response, options);
            var input = Single(request.RootElement, "input");
            var content = Single(input, "content");
            var data = content.GetProperty("data");
            var question = Single(request.RootElement, "questions");
            var answer = Single(response.RootElement, "answers");
            if (!Has(request.RootElement, "model", LunaResponses.Model) || !Has(response.RootElement, "model", LunaResponses.Model) ||
                !Has(content, "type", "input_json") || !Describes(data.GetProperty("left"), pair.Left) ||
                !Describes(data.GetProperty("right"), pair.Right) || !Has(question, "type", "predicate") ||
                !Has(question, "name", Predicate) || !Has(answer, "name", Predicate))
                return false;

            return Refused
                ? Probability is null && Has(answer, "type", "refusal")
                : Probability is >= 0 and <= 1 && Has(answer, "type", "predicate") &&
                  answer.GetProperty("probability").TryGetDecimal(out var score) && score == Probability;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or InvalidDataException)
        {
            return false;
        }
    }

    private static JsonElement Single(JsonElement parent, string name)
    {
        var items = parent.GetProperty(name);
        return items.GetArrayLength() == 1 ? items[0] : throw new JsonException();
    }

    private static bool Describes(JsonElement input, ConceptDecisionDescription description) =>
        Has(input, "label", description.Label) && Has(input, "scope", description.Scope);

    private static bool Has(JsonElement element, string name, string value) =>
        ArchivedDocumentAnalysis.HasValue(element, name, value);

    public override string ToString() => nameof(ArchivedConceptJudgment);
}
