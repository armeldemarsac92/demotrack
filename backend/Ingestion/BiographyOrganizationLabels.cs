using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal static partial class BiographyOrganizationLabels
{
    private const string LabelWord = @"[\p{L}\p{Nd}][\p{L}\p{M}\p{Nd}]*";
    private const string PlaceWord = @"\p{Lu}[\p{Ll}\p{M}]+";
    private const string PlaceName = PlaceWord + @"(?:(?:[‐‑-](?:(?:de|du|des|la|le|les)[‐‑-])?| | (?:de |du |des |de la |d['’]))" + PlaceWord + @")*";
    private static readonly char[] LabelSeparators = [' ', ',', '\'', '’', '-', '‐', '‑', '&'];

    internal static (string Name, string? Abbreviation)? ReadAppointmentLabel(string value)
    {
        if (value.Length is < 2 or > 180 || AmbiguousOrganizationLabel().IsMatch(value))
            return null;

        var label = AppointmentLabel().Match(value);
        if (!label.Success)
            return null;

        var name = label.Groups["name"].Value;
        var abbreviation = label.Groups["abbreviation"];
        return !abbreviation.Success || HasMatchingInitials(name, abbreviation.Value)
            ? (name, abbreviation.Success ? abbreviation.Value : null) : null;
    }

    // A geographic complement may qualify the employer. Return only the explicit name and acronym as evidence.
    internal static (string Name, string Acronym)? ReadExplicitAcronym(string observedLabel)
    {
        if (observedLabel.Length is < 2 or > 180)
            return null;

        var label = ExplicitLabel().Match(observedLabel);
        if (!label.Success)
            return null;

        var name = label.Groups["name"].Value;
        var acronym = label.Groups["acronym"].Value;
        return !AmbiguousOrganizationLabel().IsMatch(name.Replace('’', '\'')) && HasMatchingInitials(name, acronym)
            ? (name, acronym) : null;
    }

    private static bool HasMatchingInitials(string name, string abbreviation)
    {
        var initials = string.Concat(name.Split(LabelSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Where(word => word.ToLowerInvariant() is not ("à" or "au" or "aux" or "d" or "de" or "des" or "du" or "en" or "et" or "l" or "la" or "le" or "les"))
            .Select(word => word.Normalize(NormalizationForm.FormD)[0]));
        return string.Equals(abbreviation, initials, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\A(?<name>" + LabelWord + @"(?:(?:['‐‑-]|, | & | )" + LabelWord + @")*)(?: \((?<abbreviation>\p{L}{2,12})\))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AppointmentLabel();

    [GeneratedRegex(@"\A(?<name>" + LabelWord + @"(?:(?:['’‐‑-]|, | & | )" + LabelWord + @")*) \((?<acronym>[A-Z][A-Z0-9]{1,11})\)" +
        @"(?: (?:de |du |des |d['’])" + PlaceName + @")?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ExplicitLabel();

    [GeneratedRegex(@"\bou\b|\bet (?:de l'|du |de la |des )?(?:direction|institut|ministère|association|agence|établissement|société)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex AmbiguousOrganizationLabel();
}
