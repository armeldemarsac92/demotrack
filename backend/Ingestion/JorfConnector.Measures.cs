using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    internal const string SignatureDelegation = "delegation_signature";
    internal const string ContinuedSecondment = "maintien_detachement";

    private static string? ReadAdditionalMeasureKind(string? title)
    {
        if (title is null || title.Length > 700)
        {
            return null;
        }

        var match = AdditionalMeasureTitle().Match(title);
        if (!match.Success || ActTitle().IsMatch(title))
        {
            return null;
        }

        return match.Groups["delegation"].Success ? SignatureDelegation : ContinuedSecondment;
    }

    [GeneratedRegex(@"\bportant (?:(?<delegation>délégation de signature)|maintien (?:en (?:position de )?|dans la position de )détachement)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdditionalMeasureTitle();
}
