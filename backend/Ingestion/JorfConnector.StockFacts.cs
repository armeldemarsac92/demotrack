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

    // The title and holder come from one cited proposition. Verify their exact
    // pairing against the complete clause, including intervening list headings.
    internal static JorfFact? CitedDecision(JorfArticleScope article, int index, string kind, string holder,
        string role, string? office, string? effective, HashSet<int> cited)
    {
        var lines = article.Segments!;
        var statement = CabinetLine(lines[index]);
        if (!CabinetSigner().IsMatch(holder) || ExcludedScope().IsMatch(statement) || CompoundDecision().IsMatch(statement) ||
            ConditionalMeasure().IsMatch(statement) || CabinetCondition().IsMatch(statement) || OtherCabinetSubject().IsMatch(role) ||
            CabinetAssignment().IsMatch(role) || CabinetDateMention().IsMatch(role))
            return null;

        var day = ReadCabinetEffectiveDate(statement);
        var clause = statement.TrimEnd(' ', '.', ';');
        if (day is not null && EffectiveDate().Match(clause) is { Success: true } date && date.Index + date.Length == clause.Length)
            clause = clause[..date.Index].TrimEnd(' ', ',');

        bool Title(string value) => value == role ||
            office is not null && (value == $"{role} au {office}" || value == $"{role}, au {office}");

        string? heading = null, locator = null;
        var member = (kind == "nomination" ? Appointment() : EndOfOffice()).Match(clause);
        if (member.Success)
        {
            var person = member.Groups["name"];
            var function = member.Groups["role"];
            var between = clause[(person.Index + person.Length)..function.Index];
            if (!JorfAppointmentEvidence.SameName(person.Value, holder) || !Title(function.Value) ||
                OtherCabinetSubject().IsMatch(between) || between.IndexOfAny(['.', '!', '?', ';']) >= 0)
                return null;
        }
        else if (kind == "fin_fonctions")
        {
            if (JorfAppointmentEvidence.EndingRole(clause, holder) is not { } title || !Title(title))
                return null;
        }
        else
        {
            var header = CabinetEntries(lines).Where(e => e.Index == index).Select(e => e.Header).FirstOrDefault(-1);
            if (header < 0 || !cited.Contains(header))
                return null;
            heading = CabinetLine(lines[header]);
            var line = clause.TrimStart('-', ' ');
            if (line != $"{role} : M. {holder}" && line != $"{role} : Mme {holder}" &&
                line != $"M. {holder}, {role}" && line != $"Mme {holder}, {role}" &&
                !(line == $"{role} : {holder}" && CabinetPrimeMinisterMember().IsMatch(line)))
                return null;
            day ??= ReadCabinetEffectiveDate(heading);
            locator = ArticleLocator(article.Path!, article.ArticleId, header);
        }

        return CreateFact(article.ArticleId, article.Path!, index, kind, holder, statement,
            effective == day ? day : null, locator, heading, extractedRoleTitle: role);
    }

    // Record the same ordered relation on a corrected article, even if it is
    // never submitted for reading. Adding an unrelated member leaves it intact.
    internal static IEnumerable<(int Index, int Header)> CabinetEntries(string[] lines)
    {
        var header = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = CabinetLine(lines[i]);
            if (CollectiveCabinetHeading().IsMatch(line) || CabinetCollectiveHeading().IsMatch(line))
            {
                header = CabinetCondition().IsMatch(line) || ConditionalMeasure().IsMatch(line) ? -1 : i;
                continue;
            }
            if (header < 0 || CabinetSubheading(line))
                continue;
            yield return (i, header);
            // Do not require the other members of the list to have recognized jobs.
            if (!CollectiveCabinetMember().IsMatch(line) && !CabinetPrimeMinisterMember().IsMatch(line) &&
                (line.EndsWith(':') || CabinetAssignment().IsMatch(line) ||
                CabinetCondition().IsMatch(line) || CompoundDecision().IsMatch(line) ||
                !(line.Contains(" : M. ", StringComparison.Ordinal) || line.Contains(" : Mme ", StringComparison.Ordinal))))
                header = -1;
        }
    }

    // A subheading can introduce a department of the same cabinet. A change of
    // authority or a new decision breaks the link with the cited heading.
    private static bool CabinetSubheading(string line)
    {
        var label = line.TrimStart('-', ' ').TrimEnd(':', ' ');
        if (label.Length > 0 && !OtherCabinetPole().IsMatch(label) &&
            PrimeMinisterCabinetPole().IsMatch(char.ToUpperInvariant(label[0]) + label[1..] + " :"))
            return true;
        return (line.StartsWith("A la ", StringComparison.Ordinal) || line.StartsWith("À la ", StringComparison.Ordinal))
            && (line.EndsWith(" du cabinet :", StringComparison.Ordinal) || line.EndsWith(" de cabinet :", StringComparison.Ordinal))
            && !OtherCabinetPole().IsMatch(line[..line.LastIndexOf(" cabinet ", StringComparison.Ordinal)])
            && !CabinetCondition().IsMatch(line);
    }

    private static string? StockRoleTitle(string role)
    {
        var text = role.TrimEnd(' ', '.', ';');
        var withDate = CabinetTerminalDate().Match(text);
        var title = withDate.Success ? withDate.Groups["role"].Value.TrimEnd() : text;
        return title.Length > 0 && !CabinetDateMention().IsMatch(title) &&
            !OtherCabinetSubject().IsMatch(title) && !CompoundDecision().IsMatch(title) ? title : null;
    }

    internal sealed record StockCabinetEvidence(string AuthorityExcerpt, string AuthorityLocator, string SignatureExcerpt, string SignatureLocator)
    {
        public long RetainedBytes => 96 + 2L * (AuthorityExcerpt.Length + AuthorityLocator.Length + SignatureExcerpt.Length + SignatureLocator.Length);

        public JorfFact Attest(JorfFact fact, string textId, string title, DateOnly publishedOn, DateOnly? signedOn)
        {
            if (fact.Kind != "nomination" || signedOn is not { } signed || ParseDate(fact.EffectiveAt) is not { } effective)
                return fact;

            var cabinet = new JorfCabinetArticle(textId, fact.ArticleId, title, fact.PersonName,
                publishedOn, signed, effective, fact.Excerpt, fact.Locator, fact.ContextExcerpt, fact.ContextLocator,
                AuthorityExcerpt, AuthorityLocator, SignatureExcerpt, SignatureLocator);
            return cabinet.Read() is { } appointment
                ? fact with { Cabinet = cabinet, ExtractedRoleTitle = appointment.Role }
                : fact;
        }
    }
}
