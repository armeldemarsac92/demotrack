using System.Globalization;
using System.Text.RegularExpressions;

namespace Demotrack.Canonical;

// Validate only a complete calendar heading in the supplied edition.
internal static class HearingDate
{
    internal static DateOnly? Parse(string heading, DateOnly depositedOn)
    {
        const string prefix = "Séance du ";
        if (heading.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            heading = heading[prefix.Length..];

        // Some headings name the delegation after the date. A second possible date is ambiguous.
        var separator = heading.IndexOf(" - ", StringComparison.Ordinal);
        if (separator >= 0)
        {
            if (heading.AsSpan(separator).ContainsAnyInRange('0', '9'))
                return null;
            heading = heading[..separator];
        }

        var normalized = Regex.Replace(heading, @"\b1er ", "1 ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return DateOnly.TryParseExact(normalized, ["dddd d MMMM yyyy", "d MMMM yyyy"],
            CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var date) && date <= depositedOn ? date : null;
    }
}
