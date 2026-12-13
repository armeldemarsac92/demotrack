using AngleSharp.Dom;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class AssembleeHearingConnector
{
    private const string GroupPrefix = "Groupe ";

    private static AssembleeHearingAffiliation? ReadInformationAffiliation(
        IElement element, string text, string locator, ref string? organization)
    {
        if (text.StartsWith("– ", StringComparison.Ordinal))
            organization = ReadOrganizationLabel(element, text[2..]);
        else if (text.Length > 0)
        {
            var person = PersonLine().Match(text);
            if (!person.Success)
                organization = null;
            else if (organization is not null && ReadExplicitGroupRole(organization, person.Groups["role"].Value) is { } role)
                return new AssembleeHearingAffiliation(organization, person.Groups["name"].Value, role, locator, text);
        }

        return null;
    }

    private static bool IsGroupLabel(string? organization) =>
        organization?.StartsWith(GroupPrefix, StringComparison.OrdinalIgnoreCase) == true;

    private static string? ReadExplicitGroupRole(string? organization, string title)
    {
        var group = BudgetGroupSuffix().Match(title);
        if (organization is null || !IsGroupLabel(organization) || !group.Success ||
            !string.Equals(group.Groups["organization"].Value, organization[GroupPrefix.Length..],
                StringComparison.OrdinalIgnoreCase))
            return null;

        var role = title[..group.Index];
        return ExplicitGroupRole().IsMatch(role) ? role : null;
    }

    [GeneratedRegex(@"\A(?:(?:président(?:e)?|direct(?:eur|rice) général(?:e)?|secrétaire général(?:e)?)|" +
        @"(?:direct(?:eur|rice)|responsable|chargé(?:e)?|délégué(?:e)?) (?:des affaires publiques|des affaires institutionnelles|" +
        @"des relations (?:institutionnelles|publiques|extérieures)|de la communication))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitGroupRole();
}
