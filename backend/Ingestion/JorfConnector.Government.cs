using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    internal static bool AppointsHeadOfGovernment(JorfAct act) =>
        ReadGovernmentAct(act.Nature, act.Title) == GovernmentAct.PrimeMinisterAppointment;

    private static GovernmentAct? ReadGovernmentAct(string? nature, string? title)
    {
        if (nature != "DECRET" || title is not { Length: <= 700 })
        {
            return null;
        }

        if (GovernmentCompositionTitle().IsMatch(title))
        {
            return GovernmentAct.Composition;
        }

        return PrimeMinisterAppointmentTitle().IsMatch(title) ? GovernmentAct.PrimeMinisterAppointment : null;
    }

    private static DateOnly? ReadPrimeMinisterSignature(
        string title, string? metadataDate, DateOnly publication, bool allowMissing = false)
    {
        var titleDate = PrimeMinisterAppointmentTitle().Match(title).Groups["date"].Value.ToLowerInvariant();
        if (ParseFrenchDate(titleDate) is not { Year: >= 1990 } signature || signature > publication)
        {
            return null;
        }

        // Some historical decrees retain the date only in the title shared by text and article.
        return metadataDate switch
        {
            "2999-01-01" => signature,
            null when allowMissing => signature,
            _ => ParseDate(metadataDate) == signature ? signature : null
        };
    }

    private static DateOnly? ReadActSignature(GovernmentAct? act, string? title, string? metadataDate,
        DateOnly publication, bool stock, bool article = false)
    {
        if (act == GovernmentAct.PrimeMinisterAppointment)
        {
            return ReadPrimeMinisterSignature(title!, metadataDate, publication, allowMissing: article);
        }

        var metadata = ParseDate(metadataDate);
        if (!stock || act != GovernmentAct.Composition)
        {
            return metadata;
        }

        var titleDate = GovernmentCompositionTitle().Match(title!).Groups["date"].Value.ToLowerInvariant();
        return metadata is { } signature && signature <= publication && ParseFrenchDate(titleDate) == signature
            ? signature : null;
    }

    private static List<JorfFact> ReadPrimeMinisterAppointment(string id, string path, string[] excerpts, bool stock)
    {
        if (excerpts is not [{ Length: <= 700 } clause])
        {
            return [];
        }

        var excerpt = Whitespace().Replace(clause, " ").Trim();
        var appointment = (stock ? StockPrimeMinisterAppointmentClause() : PrimeMinisterAppointmentClause()).Match(excerpt);
        var effectiveAt = stock && appointment.Groups["effective"].Success ? ReadEffectiveDate(excerpt) : null;
        return appointment.Success && (!appointment.Groups["effective"].Success || effectiveAt is not null)
            ? [CreateFact(id, path, 0, "nomination", appointment.Groups["name"].Value, excerpt,
                effectiveAt, governmentRole: appointment.Groups["role"].Value)]
            : [];
    }

    private static List<JorfFact> ReadGovernmentFacts(string id, string path, string[] excerpts, bool stock)
    {
        var facts = new List<JorfFact>();
        if (excerpts.Length < 2)
        {
            return facts;
        }

        var heading = Whitespace().Replace(excerpts[0], " ").Trim();
        var appointment = (stock ? StockGovernmentAppointmentHeading() : GovernmentAppointmentHeading()).Match(heading);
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
            if (appointment.Groups["councilParticipation"].Success && !acceptedRole.IsMatch(member.Groups["role"].Value))
            {
                member = GovernmentHighCommissionerAppointee().Match(excerpt);
            }

            var delegatedTo = member.Groups["delegatedTo"];
            var role = member.Groups["role"].Value + delegatedTo.Value;
            var femaleAppointee = excerpt.StartsWith("Mme ", StringComparison.Ordinal);
            if (!member.Success || (!delegatedTo.Success && !acceptedRole.IsMatch(role)) ||
                (delegatedTo.Success && femaleAppointee != (member.Groups["pronoun"].Value == "Elle")) || OtherCabinetSubject().IsMatch(role) ||
                CompoundDecision().IsMatch(excerpt) || CabinetDateMention().IsMatch(role))
            {
                break;
            }

            if (delegation.Length > 0)
            {
                var minister = femaleAppointee ? "ministre déléguée" : "ministre délégué";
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

    [GeneratedRegex(@"\ADécret du (?<date>" + CalendarDatePattern + @") relatif à la composition du Gouvernement\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentCompositionTitle();

    [GeneratedRegex(@"\AD[ée]cret du (?<date>" + CalendarDatePattern + @") +portant nomination (?:du Premier ministre|de la Première ministre)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PrimeMinisterAppointmentTitle();

    [GeneratedRegex(@"\A(?:Art\. 1er\. - )?" + NamePattern + @" est (?:nommé (?<role>Premier ministre)|nommée (?<role>Première ministre))\.\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrimeMinisterAppointmentClause();

    [GeneratedRegex(@"\A(?:Art\. 1er\. - )?" + NamePattern + @" est (?:nommé (?<role>Premier ministre)|nommée (?<role>Première ministre))" +
        @"(?<effective>,? à compter du " + CalendarDatePattern + @")?\.\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex StockPrimeMinisterAppointmentClause();

    [GeneratedRegex(@"\ASont nommé(?:e)?s (?:ministres|membres du Gouvernement|(?:ministres délégué(?:e)?s)(?<delegation> auprès du Premier ministre)(?: et participent au conseil des ministres)?)" +
        @"(?:,? à compter du " + CalendarDatePattern + @")? *:\z", RegexOptions.CultureInvariant)]
    private static partial Regex GovernmentAppointmentHeading();

    [GeneratedRegex(@"\ASont nommé(?:e)?s (?:ministres|membres du Gouvernement(?<councilParticipation> et participent au conseil des ministres pour les affaires relevant de leurs attributions)?|(?:ministres délégué(?:e)?s)(?<delegation> auprès du Premier ministre)(?: et participent au conseil des ministres)?)" +
        @"(?:,? à compter du " + CalendarDatePattern + @")? *:\z", RegexOptions.CultureInvariant)]
    private static partial Regex StockGovernmentAppointmentHeading();

    [GeneratedRegex(@"\A" + NamePattern + @", (?<role>[^.;!?«»]+?)(?<effective>,? à compter du " + CalendarDatePattern + @")? *[.;]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex GovernmentAppointee();

    [GeneratedRegex(@"\A" + NamePattern +
        @", (?<role>haute?-commissaire (?:au |aux |à la |à l['’]|pour )\p{L}[^.:;,!?«»]*?)" +
        @"(?<effective>,? à compter du " + CalendarDatePattern + @")?\. " +
        @"(?:(?<pronoun>Il) est délégué|(?<pronoun>Elle) est déléguée)" +
        @"(?<delegatedTo> auprès (?:du Premier ministre|(?:du ministre|de la ministre)(?: (?:de |du |des |d['’])\p{L}[^.:;,!?«»]*?)?)) *[.;]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex GovernmentHighCommissionerAppointee();

    [GeneratedRegex(@"\A(?:(?:garde des sceaux, )?ministre|secrétaire d['’][ÉE]tat)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentMinisterialRole();

    [GeneratedRegex(@"\A(?:chargé(?:e)? (?:de |du |des |d['’])\S|porte-parole du Gouvernement\z)",
        RegexOptions.CultureInvariant)]
    private static partial Regex GovernmentDelegatedRemit();

    private enum GovernmentAct
    {
        Composition,
        PrimeMinisterAppointment
    }
}
