using System.Text.Json;

namespace Demotrack.Canonical;

internal sealed record PositionRevisionEvidence(string Title, string Producer, string Url, string License,
    string Sha256, string Locator, string Version, string CollectedAt, string? PublishedAt, string[] CorrectedFields)
{
    internal static PositionRevisionEvidence[]? FromJson(string? value) => value is null ? null :
        JsonSerializer.Deserialize<PositionRevisionEvidence[]>(value, JsonSerializerOptions.Web);
}
