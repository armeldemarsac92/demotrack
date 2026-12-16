using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    private static bool CabinetTitlesMatch(string? articleTitle, string versionTitle) => articleTitle is not null &&
        SameCabinetAuthority(CabinetLine(articleTitle), CabinetLine(versionTitle));

    private static StockCabinetEvidence? ReadStockCabinetEvidence(XElement version, string path, string id)
    {
        var visas = ReadStockVersionLines(version, "VISAS");
        var signatures = ReadStockVersionLines(version, "SIGNATAIRES");
        return visas is [{ Length: <= 700 } authority, .., var order] && order.Equals("Arrête :", StringComparison.OrdinalIgnoreCase)
            && visas.Skip(1).SkipLast(1).All(line => CabinetVisaCitation().IsMatch(line))
            && signatures is [var dateLine, var signatureLine] &&
            dateLine.Length + signatureLine.Length < 300
            ? new StockCabinetEvidence(authority, $"{path} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({id})",
                $"{dateLine}\n{signatureLine}", $"{path} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({id})")
            : null;
    }

    [GeneratedRegex(@"\AVu (?:le\s|la\s|les\s|l['’])\S.*[;,]\z", RegexOptions.CultureInvariant)]
    private static partial Regex CabinetVisaCitation();

    private static string[] ReadStockVersionLines(XElement version, string section)
    {
        var group = version.Element(section);
        return group?.Element("CONTENU") is { } content && version.Elements(section).Count() == 1 &&
            group.Elements().Count() == 1 && group.Nodes().OfType<XText>().All(text => string.IsNullOrWhiteSpace(text.Value))
                ? ArticleLines(content) : [];
    }

    private static JorfFact WithStockCabinet(JorfFact fact, string textId, TextVersion version,
        StockCabinetEvidence evidence, StockRetention? retention)
    {
        if (fact.Kind != "nomination" || version.SignedAt is not { } signedAt || ParseDate(fact.EffectiveAt) is not { } effectiveAt)
        {
            return fact;
        }

        var cabinet = new JorfCabinetArticle(textId, fact.ArticleId, version.Title, fact.PersonName,
            version.PublishedAt, signedAt, effectiveAt, fact.Excerpt, fact.Locator, fact.ContextExcerpt, fact.ContextLocator,
            evidence.AuthorityExcerpt, evidence.AuthorityLocator, evidence.SignatureExcerpt, evidence.SignatureLocator);
        if (cabinet.Read() is not { } appointment)
        {
            return fact;
        }

        retention?.Add(336 + 2L * appointment.Role.Length);
        return fact with { Cabinet = cabinet, ExtractedRoleTitle = appointment.Role };
    }

    private static List<JorfFact> ReadStockPrimeMinisterCabinetFacts(string id, string path, string[] excerpts)
    {
        var facts = new List<JorfFact>();
        (string Excerpt, string Locator)? heading = null;
        for (var index = 0; index < excerpts.Length; index++)
        {
            var excerpt = CabinetLine(excerpts[index]);
            if (excerpt.Length > 700)
            {
                heading = null;
                continue;
            }

            if (CabinetPrimeMinisterHeading().IsMatch(excerpt))
            {
                heading = (excerpt, ArticleLocator(path, id, index));
                continue;
            }

            if (heading is not { } context ||
                (PrimeMinisterCabinetPole().IsMatch(excerpt) && !OtherCabinetPole().IsMatch(excerpt)))
            {
                continue;
            }

            var member = CabinetPrimeMinisterMember().Match(excerpt);
            var role = member.Groups["role"].Value.TrimEnd();
            var effective = member.Groups["effective"];
            var effectiveAt = effective.Success ? ReadEffectiveDate(excerpt) : null;
            if (!member.Success || role.EndsWith(',') || OtherCabinetSubject().IsMatch(role) || CabinetAssignment().IsMatch(role) ||
                CabinetCompetingJob().IsMatch(role) || CabinetDateMention().IsMatch(role) || CompoundDecision().IsMatch(excerpt) ||
                CabinetCondition().IsMatch(excerpt) ||
                (effective.Success ? effectiveAt is null || CabinetDateMention().Count(excerpt) != 1 : CabinetDateMention().IsMatch(excerpt)))
            {
                heading = null;
                continue;
            }

            facts.Add(CreateFact(id, path, index, "nomination", member.Groups["name"].Value, excerpt,
                effectiveAt, context.Locator, context.Excerpt, extractedRoleTitle: role));
        }

        return facts;
    }

    private const string PoleWord = @"\p{L}[\p{L}\p{M}]*(?:['’‐‑-]\p{L}[\p{L}\p{M}]*)*";

    [GeneratedRegex(@"\A(?:Au pôle|Pôle) " + PoleWord + @"(?:,? " + PoleWord + @")* *:\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PrimeMinisterCabinetPole();

    [GeneratedRegex(@"\b(?:cabinet|ministres?|ministères?|auprès|présidences?|président(?:e)?s?|secrétariats?)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex OtherCabinetPole();

    private static string? StockRoleTitle(string role)
    {
        var text = role.TrimEnd(' ', '.', ';');
        var withDate = CabinetTerminalDate().Match(text);
        var title = withDate.Success ? withDate.Groups["role"].Value.TrimEnd() : text;
        return title.Length > 0 && !CabinetDateMention().IsMatch(title) &&
            !OtherCabinetSubject().IsMatch(title) && !CompoundDecision().IsMatch(title) ? title : null;
    }

    private sealed record StockCabinetEvidence(string AuthorityExcerpt, string AuthorityLocator, string SignatureExcerpt, string SignatureLocator)
    {
        public long RetainedBytes => 96 + 2L * (AuthorityExcerpt.Length + AuthorityLocator.Length + SignatureExcerpt.Length + SignatureLocator.Length);
    }
}
