using AngleSharp.Dom;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class AssembleeHearingConnector
{
    private const string GroupPrefix = "Groupe ";

    private static IEnumerable<AssembleeHearingAffiliation> ReadExplicitGroupAffiliations(
        IDocument html, string reportKey, CancellationToken token)
    {
        foreach (var heading in html.QuerySelectorAll("body > div[class^='assnatSection'] > p"))
        {
            token.ThrowIfCancellationRequested();
            if (!IsSectionHeading(heading) || !BudgetAppendixLabel().IsMatch(NormalizeText(CoverText(heading))) ||
                heading.ParentElement is not { } body || !ReportBodySection().IsMatch(body.ClassName ?? "") ||
                heading.QuerySelectorAll("a[id]").Where(anchor => !string.IsNullOrWhiteSpace(anchor.TextContent))
                    .ToArray() is not [{ Id.Length: > 0 } anchor])
                continue;

            var paragraphNumber = 0;
            string? organization = null;
            for (var block = heading.NextElementSibling; block is { LocalName: "p" }; block = block.NextElementSibling)
            {
                token.ThrowIfCancellationRequested();
                if (IsSectionHeading(block) || block.QuerySelector("a[href], br") is not null)
                    break;

                paragraphNumber++;
                var text = Text(block);
                if (SectionBoundaryLabel().IsMatch(text))
                    break;
                if (text.Length == 0)
                    continue;
                if (text.StartsWith("– ", StringComparison.Ordinal))
                {
                    organization = ReadOrganizationLabel(block, text[2..]);
                    continue;
                }

                var person = PersonLine().Match(text);
                if (!person.Success)
                {
                    organization = null;
                    continue;
                }

                if (organization is not null && ReadExplicitGroupRole(organization, person.Groups["role"].Value) is { } role)
                    yield return new AssembleeHearingAffiliation(organization, person.Groups["name"].Value, role,
                        $"{reportKey}#{anchor.Id} / annexe / paragraphe {paragraphNumber}", text);
            }
        }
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
