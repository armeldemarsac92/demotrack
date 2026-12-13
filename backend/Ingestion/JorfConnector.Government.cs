using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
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

    private static DateOnly? GovernmentTitleDate(GovernmentAct act, string title)
    {
        var format = act == GovernmentAct.Composition ? GovernmentCompositionTitle() : PrimeMinisterAppointmentTitle();
        return ParseFrenchDate(format.Match(title).Groups["date"].Value.ToLowerInvariant());
    }

    private static DateOnly? ReadGovernmentSignature(
        GovernmentAct act, string title, string? metadataDate, DateOnly publication, bool article = false)
    {
        if (GovernmentTitleDate(act, title) is not { Year: >= 1990 } signature || signature > publication)
        {
            return null;
        }

        // Historical appointments to the head of government can preserve the date only in the shared title.
        return (act, metadataDate) switch
        {
            (GovernmentAct.PrimeMinisterAppointment, "2999-01-01") => signature,
            (GovernmentAct.PrimeMinisterAppointment, null) when article => signature,
            _ => ParseDate(metadataDate) == signature ? signature : null
        };
    }

    private static bool GovernmentArticleIsSilent(XElement article, XElement content, IReadOnlyList<string> excerpts) =>
        excerpts.Count > 0
        && article.Elements("BLOC_TEXTUEL").Count() == 1
        && content.Parent!.Elements().Count() == 1
        && content.DescendantNodes().All(node => node is XText or XComment ||
            node is XElement element && element.Name.Namespace == XNamespace.None
                && element.Name.LocalName is "p" or "div" or "br" or "ul" or "ol" or "li")
        && !GovernmentEffectiveDateMention().IsMatch(Whitespace().Replace(string.Join(' ', excerpts), " "));

    private static JorfFact? ReadPrimeMinisterAppointmentProof(string id, string clause)
    {
        if (clause.Length > 700)
            return null;

        var excerpt = Whitespace().Replace(clause, " ").Trim();
        var appointment = PrimeMinisterAppointmentClause().Match(excerpt);
        var effectiveAt = appointment.Groups["effective"].Success ? ReadEffectiveDate(excerpt) : null;
        return appointment.Success && (!appointment.Groups["effective"].Success || effectiveAt is not null)
            ? CreateFact(id, "", 0, "nomination", appointment.Groups["name"].Value, excerpt,
                effectiveAt, governmentRole: appointment.Groups["role"].Value)
            : null;
    }

    internal static JorfFact? ReadGovernmentAppointmentProof(
        string title, string articleId, string excerpt, string? heading, DateOnly signedOn)
    {
        if (ReadGovernmentAct("DECRET", title) is not { } act || GovernmentTitleDate(act, title) != signedOn)
            return null;

        return act switch
        {
            GovernmentAct.PrimeMinisterAppointment when heading is null =>
                ReadPrimeMinisterAppointmentProof(articleId, excerpt),
            GovernmentAct.Composition when heading is not null =>
                ReadGovernmentCompositionProof(articleId, heading, excerpt),
            _ => null
        };
    }

    private static JorfFact? ReadGovernmentCompositionProof(string id, string heading, string excerpt)
    {
        heading = Whitespace().Replace(heading, " ").Trim();
        excerpt = Whitespace().Replace(excerpt, " ").Trim();
        var appointment = GovernmentAppointmentHeading().Match(heading);
        if (!appointment.Success || excerpt.Length > 700)
            return null;

        var delegation = appointment.Groups["delegation"].Value;
        var acceptedRole = delegation.Length > 0 ? GovernmentDelegatedRemit() : GovernmentMinisterialRole();
        var headingDate = ReadEffectiveDate(heading);
        if (CabinetDateMention().IsMatch(heading) && headingDate is null)
            return null;

        var member = GovernmentAppointee().Match(excerpt);
        if (appointment.Groups["councilParticipation"].Success && !acceptedRole.IsMatch(member.Groups["role"].Value))
            member = GovernmentHighCommissionerAppointee().Match(excerpt);

        var delegatedTo = member.Groups["delegatedTo"];
        var role = member.Groups["role"].Value + delegatedTo.Value;
        var femaleAppointee = excerpt.StartsWith("Mme ", StringComparison.Ordinal);
        if (!member.Success || (!delegatedTo.Success && !acceptedRole.IsMatch(role)) ||
            (delegatedTo.Success && femaleAppointee != (member.Groups["pronoun"].Value == "Elle")) ||
            OtherCabinetSubject().IsMatch(role) || CompoundDecision().IsMatch(excerpt) || CabinetDateMention().IsMatch(role))
            return null;

        if (delegation.Length > 0)
        {
            var minister = femaleAppointee ? "ministre déléguée" : "ministre délégué";
            role = $"{minister}{delegation}, {role}";
        }

        var effectiveAt = member.Groups["effective"].Success ? ReadEffectiveDate(excerpt) : headingDate;
        return member.Groups["effective"].Success && effectiveAt is null ? null :
            CreateFact(id, "", 1, "nomination", member.Groups["name"].Value, excerpt,
                effectiveAt, ArticleLocator("", id, 0), heading, role);
    }

    [GeneratedRegex(@"\ADécret du (?<date>" + CalendarDatePattern + @") relatif à la composition du Gouvernement\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentCompositionTitle();

    [GeneratedRegex(@"\AD[ée]cret du (?<date>" + CalendarDatePattern + @") +portant nomination (?:du Premier ministre|de la Première ministre)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PrimeMinisterAppointmentTitle();

    [GeneratedRegex(@"\A(?:Art\. 1er\. - )?" + NamePattern + @" est (?:nommé (?<role>Premier ministre)|nommée (?<role>Première ministre))" +
        @"(?<effective>,? à compter du " + CalendarDatePattern + @")?\.\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrimeMinisterAppointmentClause();

    [GeneratedRegex(@"\b(?:à compter|à partir|avec effet|en vigueur|" +
        @"(?:prend|prennent|prendra|prendront)(?: immédiatement)? effet|date d['’]effet|effet immédiat|" +
        @"application immédiate|applicable|s['’]applique|rétroacti\p{L}*|" + CalendarDatePattern + @")\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GovernmentEffectiveDateMention();

    [GeneratedRegex(@"\ASont nommé(?:e)?s (?:ministres|membres du Gouvernement(?<councilParticipation> et participent au conseil des ministres pour les affaires relevant de leurs attributions)?|(?:ministres délégué(?:e)?s)(?<delegation> auprès du Premier ministre)(?: et participent au conseil des ministres)?)" +
        @"(?:,? à compter du " + CalendarDatePattern + @")? *:\z", RegexOptions.CultureInvariant)]
    private static partial Regex GovernmentAppointmentHeading();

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
