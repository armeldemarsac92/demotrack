using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    private const string SignatureDelegation = "delegation_signature";
    private const string ContinuedSecondment = "maintien_detachement";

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

    private static List<JorfFact> ReadAdditionalMeasureFacts(string id, string path, string[] excerpts, string kind)
    {
        var facts = new List<JorfFact>();
        (string Excerpt, string Locator, string? EffectiveAt)? collective = null;
        for (var index = 0; index < excerpts.Length; index++)
        {
            var excerpt = Whitespace().Replace(excerpts[index], " ").Trim();
            if (excerpt.Length is < 20 or > 700 || ExcludedScope().IsMatch(excerpt))
            {
                collective = null;
                continue;
            }

            var match = kind == SignatureDelegation
                ? IndividualSignatureDelegation().Match(excerpt)
                : SecondmentContinuation().Match(excerpt);
            if (match.Success && !OtherCabinetSubject().IsMatch(match.Groups["description"].Value) &&
                !OtherCabinetSubject().IsMatch(match.Groups["operation"].Value) && !ConditionalMeasure().IsMatch(excerpt))
            {
                collective = null;
                facts.Add(CreateFact(id, path, index, kind, match.Groups["name"].Value, excerpt,
                    ReadMeasureEffectiveDate(match.Groups["operation"].Value)));
                continue;
            }

            var introduction = kind == SignatureDelegation ? CollectiveSignatureDelegation().Match(excerpt) : null;
            if (introduction is { Success: true } && !ConditionalMeasure().IsMatch(excerpt))
            {
                collective = (excerpt, ArticleLocator(path, id, index),
                    ReadMeasureEffectiveDate(introduction.Groups["operation"].Value));
                continue;
            }

            if (collective is not { } heading)
            {
                continue;
            }

            var member = SignatureDelegate().Match(excerpt);
            if (!member.Success)
            {
                collective = null;
                continue;
            }

            var memberClause = member.Groups["operation"].Value;
            if (!OtherCabinetSubject().IsMatch(memberClause) && !ConditionalMeasure().IsMatch(memberClause) &&
                !AdditionalSentence().IsMatch(memberClause) && !SeparateAssertion().IsMatch(memberClause) &&
                !Reservation().IsMatch(memberClause))
            {
                facts.Add(CreateFact(id, path, index, kind, member.Groups["name"].Value, excerpt,
                    ReadMeasureEffectiveDate(memberClause, heading.EffectiveAt), heading.Locator, heading.Excerpt));
            }

            if (excerpt.EndsWith('.'))
            {
                collective = null;
            }
        }

        return facts;
    }

    // The title alone never grants a power. Check the operative words in
    // the cited passage and the holder's place in the complete sentence.
    internal static JorfFact? CitedMeasure(JorfArticleScope article, int index, string holder, string nature,
        string? effective, (int Index, string Quote)[] evidence, IReadOnlyDictionary<string, string>? previous = null)
    {
        if (ReadAdditionalMeasureKind(article.Title) is not { } kind || nature != kind && nature != "autre")
            return null;

        var lines = article.Segments!;
        var statement = CabinetLine(lines[index]);
        // A person named in the acts to be signed does not receive the delegation.
        var beneficiaries = kind == SignatureDelegation
            ? statement.Split([" pour ", " à l'effet de ", " à l’effet de "], 2, StringSplitOptions.None)[0]
            : statement;
        var persons = MeasureSubjects().Matches(beneficiaries);
        if (persons.Where(m => m.Groups["name"].Value == holder).ToArray() is not [var person] ||
            ExcludedScope().IsMatch(statement) || CompoundDecision().IsMatch(statement) ||
            (kind == SignatureDelegation ? ConditionalDelegation(statement) : ConditionalMeasure().IsMatch(statement)))
            return null;

        var first = persons[0];
        var prefix = statement[..first.Index];
        var after = persons[^1].Index + persons[^1].Length;
        var anonymized = MeasureSubjects().Replace(statement[first.Index..], "#");
        if (AdditionalSentence().IsMatch(anonymized) ||
            persons.Skip(1).Any(m => !statement[..m.Index].TrimEnd().EndsWith(" et", StringComparison.Ordinal)))
            return null;

        var header = index;
        string? context = null;
        string operation;
        if (kind == SignatureDelegation)
        {
            if (prefix is not ("Délégation est donnée à " or "Délégation de signature est donnée à "))
            {
                header = DelegationEntries(lines, requireConfirmation: true).Where(e => e.Index == index).Select(e => e.Header).FirstOrDefault(-1);
                if (header < 0)
                    return null;
                context = CabinetLine(lines[header]);
            }
            if (!evidence.Any(c => c.Index == header && SignatureGrant().IsMatch(c.Quote)))
                return null;
            if (evidence.Any(c => c.Index >= 0 && c.Index != index && c.Index != header))
                return null; // Never shorten a cited scope that spans multiple clauses.
            // Descriptions of the recipient may date a different appointment.
            operation = statement[after..];
            if (context is null && !operation.TrimStart(' ', ',').StartsWith("à compter du ", StringComparison.OrdinalIgnoreCase))
                operation = statement[beneficiaries.Length..];
        }
        else
        {
            var action = SecondmentAction().Match(statement);
            if (!ListPrefix().IsMatch(prefix) || !action.Success || action.Index <= after ||
                action.Groups["plural"].Success != (persons.Count > 1) ||
                !evidence.Any(c => c.Index == index && c.Quote.Contains(action.Value, StringComparison.Ordinal)))
                return null;
            var description = statement[after..action.Index].Trim();
            if (description.Length > 0 && !(description.StartsWith(',') && description.EndsWith(',')))
                return null;
            operation = statement[(action.Index + action.Length)..];
        }

        var day = ReadMeasureEffectiveDate(operation.TrimEnd('.', ';'), context is null ? null : ReadCabinetEffectiveDate(context));
        var fact = CreateFact(article.ArticleId, article.Path!, index, kind, holder, statement, effective == day ? day : null,
            context is null ? null : ArticleLocator(article.Path!, article.ArticleId, header), context);

        // A partial V answer could assign the shared id to a later holder.
        // Keep that assignment. For a new proof use source order, never response order.
        if (previous is not null && previous.TryGetValue("jorf:person:" + fact.Id, out var owner)
            ? owner.Equals(holder, StringComparison.OrdinalIgnoreCase) : person.Index == first.Index)
            return fact;
        var key = holder.Normalize().Replace('’', '\'').ToUpperInvariant();
        var identity = FormattableString.Invariant($"{fact.Id}\n{index}\n{header}\n{header}\n{key}");
        return fact with { Id = "jorf:fact:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) };
    }

    // Recheck the same link on a later edition, even without a new model answer.
    internal static IEnumerable<(int Index, int Header)> CollectiveEntries(string? title, string[] lines) =>
        ReadAdditionalMeasureKind(title) == SignatureDelegation ? DelegationEntries(lines, requireConfirmation: false) : CabinetEntries(lines);

    private static bool ConditionalDelegation(string line) =>
        ConditionalMeasure().IsMatch(line) || CabinetCondition().IsMatch(line) || line.Contains(" lorsque ", StringComparison.OrdinalIgnoreCase);

    private enum Grant { Confirmed, Contradicted, Unverified }

    // The heading grants the power to each listed name. An apposition may
    // describe any office. A separate assertion needs its own corroboration.
    private static Grant ListedRecipients(string line, MatchCollection people)
    {
        if (ConditionalDelegation(line) || CompoundDecision().IsMatch(line) || ExcludedScope().IsMatch(line))
            return Grant.Contradicted;
        var grant = Grant.Confirmed;
        for (var i = 0; i < people.Count; i++)
        {
            var member = people[i];
            var end = i + 1 == people.Count ? line.Length : people[i + 1].Index;
            var detail = line[(member.Index + member.Length)..end].TrimEnd(' ', '.', ';');
            if (i + 1 < people.Count && detail.EndsWith(" et", StringComparison.Ordinal))
                detail = detail[..^3].TrimEnd(',');
            if (DeniedDelegation().IsMatch(detail))
                return Grant.Contradicted;
            if (detail.Length > 0 && (!detail.StartsWith(", ", StringComparison.Ordinal) ||
                AdditionalSentence().IsMatch(detail) || SeparateAssertion().IsMatch(detail) ||
                Reservation().IsMatch(detail)))
                grant = Grant.Unverified;
        }
        return grant;
    }

    [GeneratedRegex(@"(?:\A|, )(?:(?:à |pour )?qui|dont)\b|[:;!?]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SeparateAssertion();

    // A title can precede the denial. After a possessive complement it may
    // concern someone else, so the unchanged citation remains inconclusive.
    [GeneratedRegex(@"(?:\A *|, )(?:(?!(?:de|du|des|pour|non)\b)[\p{L}-]+ )*" +
        @"(?:(?:privée? de (?:toute? |sa |son )?|sans (?:aucune? )?|qui (?:ne reçoit|n['’]a(?: reçu)?) " +
        @"(?:aucune? |(?:pas|plus) de ))(?:délégation(?: de signature)?|pouvoir de signature)|" +
        @"à qui la délégation(?: de signature)? est (?:refusée|retirée|révoquée))(?=\z|, )",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DeniedDelegation();

    [GeneratedRegex(@"\b(?:ne|privée? de|(?:exclu|refusé|révoqué|retiré)e?|désignation|confirmation)\b|\bn['’](?-i:\p{Ll})" +
        @"|(?:\A|, )non\b" +
        @"|\b(?:sans|aucune?|ni|sauf|hormis|exception|exclusion)\b[^,;]*\b(?:délégation|pouvoirs?|habilitation|signature)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Reservation();

    private static IEnumerable<(int Index, int Header)> DelegationEntries(string[] lines, bool requireConfirmation)
    {
        var header = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = CabinetLine(lines[i]);
            if (line.EndsWith(':'))
            {
                header = SignatureGrant().IsMatch(line) && !OtherCabinetSubject().IsMatch(line) &&
                    !ConditionalDelegation(line) && DelegateList().IsMatch(line) ? i : -1;
            }
            else if (header >= 0)
            {
                var people = MeasureSubjects().Matches(line);
                if (people.Count == 0 || !ListPrefix().IsMatch(line[..people[0].Index]))
                {
                    header = -1;
                    continue;
                }
                // An unchanged scope can retain a prior proof without authorizing a new claim.
                var grant = ListedRecipients(line, people);
                if (grant == Grant.Confirmed || !requireConfirmation && grant == Grant.Unverified)
                    yield return (i, header);
                if (line.EndsWith('.'))
                    header = -1;
            }
        }
    }

    [GeneratedRegex(@"\b" + NamePattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MeasureSubjects();

    [GeneratedRegex(@"\A(?:[0-9]+[.°] *|[-–] )?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ListPrefix();

    [GeneratedRegex(@"\ADélégation (?:de signature est donnée\b|est donnée\b[^;!?]*(?:à l['’]effet de|pour) signer\b)", RegexOptions.CultureInvariant)]
    private static partial Regex SignatureGrant();

    [GeneratedRegex(@"\b(?:à *:\z|aux (?:personnes|agents) (?:suivants?|suivantes|ci-après)\b)", RegexOptions.CultureInvariant)]
    private static partial Regex DelegateList();

    private const string Secondment = @" (?:dans la position de|en position de|en) détachement\b";

    [GeneratedRegex(@"\b(?:est maintenue?|(?<plural>sont maintenues?))" + Secondment, RegexOptions.CultureInvariant)]
    private static partial Regex SecondmentAction();
    private static string? ReadMeasureEffectiveDate(string operation, string? inheritedDate = null)
    {
        var dateMentions = CabinetDateMention().Count(operation);
        if (dateMentions == 0)
        {
            return inheritedDate;
        }

        var dateClause = MeasureEffectiveClause().Match(operation.TrimStart());
        return dateMentions == 1 && dateClause.Success ? ReadEffectiveDate(dateClause.Value) : null;
    }

    [GeneratedRegex(@"\bportant (?:(?<delegation>délégation de signature)|maintien (?:en (?:position de )?|dans la position de )détachement)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AdditionalMeasureTitle();

    [GeneratedRegex(@"\ADélégation est donnée à " + NamePattern +
        @", (?:(?<description>[^.;:!?]+), )?à l['’]effet de signer\b(?<operation>[ ,]+[^ .;:!?][^.;:!?]*)\.?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IndividualSignatureDelegation();

    [GeneratedRegex(@"\ADélégation est donnée à l['’]effet de signer(?<operation>, [^.;:!?]+), à *:\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CollectiveSignatureDelegation();

    [GeneratedRegex(@"\A[0-9]{1,2}\. " + NamePattern + @", (?<operation>[^:;]+)[.;]\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SignatureDelegate();

    [GeneratedRegex(@"\A" + NamePattern +
        @"(?:, (?<description>[^.;:!?]+),)? est maintenu(?:e)?" + Secondment +
        @"(?<operation>[, ](?:[^.;:!?]+))?\.?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SecondmentContinuation();

    [GeneratedRegex(@"\b(?:en cas d(?:e |u |es |['’])|en l['’]absence|sous réserve|à condition|à défaut|dans le cas où|si|" +
        @"dès lors que|pour autant que|(?:et|puis) (?:(?:il|elle) )?(?:(?:est|sera) )?réintégré(?:e)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConditionalMeasure();

    [GeneratedRegex(@"[.!?] ", RegexOptions.CultureInvariant)]
    private static partial Regex AdditionalSentence();

    [GeneratedRegex(@"(?:\A|, )à compter du " + CalendarDatePattern + @"(?=\z|, (?:afin de|pour|en qualité de)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeasureEffectiveClause();
}
