using System.Globalization;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class ConceptJudgmentTests
{
    [Theory]
    [InlineData("0", "concept-different")]
    [InlineData("0.10", "concept-different")]
    [InlineData("0.11", "concept-indeterminate")]
    [InlineData("0.50", "concept-indeterminate")]
    [InlineData("0.94", "concept-indeterminate")]
    [InlineData("0.95", "concept-equivalent")]
    [InlineData("1", "concept-equivalent")]
    public void ReadsAnEstimatedScoreUsingTheFrozenPrivateThresholds(string score, string outcome)
    {
        var result = ConceptJudgment.Read(Response($$"""{"probability":{{score}}}"""));

        Assert.NotNull(result);
        Assert.False(result.Refused);
        Assert.Equal(decimal.Parse(score, CultureInfo.InvariantCulture), result.Probability);
        Assert.Equal(outcome, result.Outcome);
    }

    [Fact]
    public void AModelRefusalHasNoScore()
    {
        var result = ConceptJudgment.Read(Envelope("""[{"type":"refusal","refusal":"Je ne peux pas répondre."}]"""));

        Assert.NotNull(result);
        Assert.True(result.Refused);
        Assert.Null(result.Probability);
        Assert.Equal("concept-refused", result.Outcome);
    }

    [Theory]
    [InlineData("texte")]
    [InlineData("{}")]
    [InlineData("""{"probability":null}""")]
    [InlineData("""{"probability":"0.95"}""")]
    [InlineData("""{"probability":-0.01}""")]
    [InlineData("""{"probability":1.01}""")]
    [InlineData("""{"probability":0.95,"probability":0.10}""")]
    [InlineData("""{"probability":0.95,"explanation":"..."}""")]
    public void AnInvalidAnswerCannotInventAScore(string text) => Assert.Null(ConceptJudgment.Read(Response(text)));

    [Fact]
    public void OnlyOneCompletedAssistantAnswerFromLunaIsAccepted()
    {
        var body = Response("""{"probability":0.95}""");
        Assert.Null(ConceptJudgment.Read(body.Replace(LunaResponses.Model, "another-model")));
        Assert.Null(ConceptJudgment.Read(body.Replace("completed", "incomplete")));
        Assert.Null(ConceptJudgment.Read(body.Replace("assistant", "user")));
        Assert.Null(ConceptJudgment.Read(Envelope("[]")));
        Assert.Null(ConceptJudgment.Read(Envelope("""[{"type":"refusal"}]""")));
        Assert.Null(ConceptJudgment.Read(Envelope("""[{"type":"output_text","text":"{\"probability\":0.95}"},{"type":"refusal","refusal":"Refus"}]""")));
    }

    private static string Response(string text) => Envelope(JsonSerializer.Serialize(new[] { new { type = "output_text", text } }));

    private static string Envelope(string content) => $$"""
        {
            "model":"{{LunaResponses.Model}}", "status":"completed",
            "output":[{"type":"reasoning"},{"type":"message","role":"assistant","status":"completed","content":{{content}}}]
        }
        """;
}
