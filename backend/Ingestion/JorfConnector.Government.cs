using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    private static bool IsGovernmentComposition(string? nature, string? title) =>
        nature == "DECRET" && title is { Length: <= 700 } && GovernmentCompositionTitle().IsMatch(title);

    private static string? ReadGovernmentTitle(XElement? context, string textId, string nature)
    {
        if (nature != "DECRET")
        {
            return null;
        }

        var title = context?.Elements("TITRE_TXT")
            .FirstOrDefault(element => Attribute(element, "id_txt") == textId)?.Value.Trim();
        return IsGovernmentComposition(nature, title) ? title : null;
    }

    private static List<JorfFact> ReadGovernmentFacts(string id, string path, string[] excerpts)
    {
        var facts = new List<JorfFact>();
        if (excerpts.Length < 2)
        {
            return facts;
        }

        var heading = Whitespace().Replace(excerpts[0], " ").Trim();
        var appointment = GovernmentAppointmentHeading().Match(heading);
        if (!appointment.Success)
        {
            return facts;
        }

        var delegation = appointment.Groups["delegation"].Value;
        var acceptedRole = delegation.Length > 0 ? GovernmentDelegatedRemit() : GovernmentMinisterialRole();
        var headingLocator = ArticleLocator(path, id, 0);
        var headingDate = ReadEffectiveDate(heading);
        if (CabinetDateMention().IsMatch(heading) && headingDate is null)
        {
            return facts;
        }
        for (var index = 1; index < excerpts.Length; index++)
        {
            var excerpt = Whitespace().Replace(excerpts[index], " ").Trim();
            if (excerpt.Length > 700)
            {
                break;
            }

            var member = GovernmentAppointee().Match(excerpt);
            var role = member.Groups["role"].Value;
            if (!member.Success || !acceptedRole.IsMatch(role) || OtherCabinetSubject().IsMatch(role) ||
                CompoundDecision().IsMatch(excerpt) || CabinetDateMention().IsMatch(role))
            {
                break;
            }

            if (delegation.Length > 0)
            {
                var minister = excerpt.StartsWith("Mme ", StringComparison.Ordinal) ? "ministre déléguée" : "ministre délégué";
                role = $"{minister}{delegation}, {role}";
            }

            var effectiveAt = member.Groups["effective"].Success ? ReadEffectiveDate(excerpt) : headingDate;
            if (member.Groups["effective"].Success && effectiveAt is null)
            {
                break;
            }
            facts.Add(CreateFact(id, path, index, "nomination", member.Groups["name"].Value, excerpt,
                effectiveAt, headingLocator, heading, role));
            if (excerpt.EndsWith('.'))
            {
                break;
            }
        }

        return facts;
    }

    [GeneratedRegex(@"\ADécret du " + CalendarDatePattern + @" relatif à la composition du Gouvernement\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentCompositionTitle();

    [GeneratedRegex(@"\ASont nommé(?:e)?s (?:ministres|membres du Gouvernement|(?:ministres délégué(?:e)?s)(?<delegation> auprès du Premier ministre)(?: et participent au conseil des ministres)?)" +
        @"(?:,? à compter du " + CalendarDatePattern + @")? *:\z", RegexOptions.CultureInvariant)]
    private static partial Regex GovernmentAppointmentHeading();

    [GeneratedRegex(@"\A" + NamePattern + @", (?<role>[^.;!?«»]+?)(?<effective>,? à compter du " + CalendarDatePattern + @")? *[.;]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex GovernmentAppointee();

    [GeneratedRegex(@"\A(?:(?:garde des sceaux, )?ministre|secrétaire d['’]État)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentMinisterialRole();

    [GeneratedRegex(@"\A(?:chargé(?:e)? (?:de |du |des |d['’])\S|porte-parole du Gouvernement\z)",
        RegexOptions.CultureInvariant)]
    private static partial Regex GovernmentDelegatedRemit();
}
