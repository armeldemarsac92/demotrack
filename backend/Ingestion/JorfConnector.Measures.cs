using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    internal const string SignatureDelegation = "delegation_signature";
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

    internal static bool IsDelegation(string? title) => ReadAdditionalMeasureKind(title) == SignatureDelegation;

    internal static string? ReviewKind(JorfAct act) =>
        IsDelegation(act.Title) ? SignatureDelegation :
        ReadGovernmentAct(act.Nature, act.Title) == GovernmentAct.Composition ? "nomination" : null;

    // Keep the nominal format of the register. A job title alone cannot
    // supply the identity of a person, even when it occurs verbatim.
    internal static bool NamesPerson(string line, string holder) =>
        MeasureSubjects().Matches(CabinetLine(line)).Any(m => m.Groups["name"].Value == holder);

    // In a shared paragraph require the individual's literal assignment
    // between this name and the next. A repeated name remains ambiguous.
    internal static bool OwnAppointment(string line, string holder, string? assignment)
    {
        var text = CabinetLine(line);
        var names = MeasureSubjects().Matches(text);
        if (names.Where(m => m.Groups["name"].Value == holder).ToArray() is not [var person])
            return false;
        if (names.Count == 1)
            return true;
        var end = names.FirstOrDefault(m => m.Index > person.Index)?.Index ?? text.Length;
        return !string.IsNullOrWhiteSpace(assignment) &&
            text[(person.Index + person.Length)..end].Contains(assignment, StringComparison.Ordinal);
    }

    internal static bool NamesAnotherPerson(string line, string holder) =>
        MeasureSubjects().Matches(CabinetLine(line)).Any(m => m.Groups["name"].Value != holder);

    // The named clause identifies the beneficiary. Other cited clauses
    // support the decision without assigning a neighbour's words to them.
    internal static JorfFact ReviewedDecision(JorfArticleScope article, int index, string holder, string? effective,
        int[] cited, IReadOnlyDictionary<string, string> owners, string? role = null)
    {
        var lines = article.Segments!;
        string Line(int at) => CabinetLine(lines[at]);
        string Locator(int at) => ArticleLocator(article.Path!, article.ArticleId, at);
        var context = cited.Where(i => i != index).Distinct().Order().ToArray();
        // A date supplied in a later paragraph can complete the same appointment.
        // Keep the full scope for repeated clauses and for limits on a delegation.
        var clause = Line(index);
        var scope = role is not null && context.Any(i => i > index) && lines.Count(l => CabinetLine(l) == clause) == 1
            ? context.TakeWhile(i => i < index).ToArray() : context;
        string? Paragraphs(int[] indices) => indices.Length == 0 ? null : string.Join('\n', indices.Select(Line));
        var fact = CreateFact(article.ArticleId, article.Path!, index, role is null ? SignatureDelegation : "nomination",
            holder, clause, effective, context.Length == 0 ? null : string.Join(" · ", context.Select(Locator)),
            Paragraphs(scope), extractedRoleTitle: role);
        if (scope != context)
            fact = fact with { ContextExcerpt = Paragraphs(context) };
        var header = context.Length > 0 && context[0] < index ? context[0] : index;
        return MeasureKey(fact, index, header, owners, MeasureSubjects().Match(fact.Excerpt).Groups["name"].Value == holder);
    }

    internal static JorfFact? CitedSecondment(JorfArticleScope article, int index, string holder, string nature,
        string? effective, (int Index, string Quote)[] evidence, IReadOnlyDictionary<string, string>? previous = null)
    {
        if (ReadAdditionalMeasureKind(article.Title) != ContinuedSecondment || nature is not (ContinuedSecondment or "autre"))
            return null;

        var statement = CabinetLine(article.Segments![index]);
        var persons = MeasureSubjects().Matches(statement);
        if (persons.Where(m => m.Groups["name"].Value == holder).ToArray() is not [var person] ||
            ExcludedScope().IsMatch(statement) || CompoundDecision().IsMatch(statement) || ConditionalMeasure().IsMatch(statement))
            return null;

        var first = persons[0];
        var after = persons[^1].Index + persons[^1].Length;
        var action = SecondmentAction().Match(statement);
        if (!ListPrefix().IsMatch(statement[..first.Index]) || !action.Success || action.Index <= after ||
            action.Groups["plural"].Success != (persons.Count > 1) ||
            !evidence.Any(c => c.Index == index && c.Quote.Contains(action.Value, StringComparison.Ordinal)) ||
            AdditionalSentence().IsMatch(MeasureSubjects().Replace(statement[first.Index..], "#")) ||
            persons.Skip(1).Any(m => !statement[..m.Index].TrimEnd().EndsWith(" et", StringComparison.Ordinal)))
            return null;
        var description = statement[after..action.Index].Trim();
        if (description.Length > 0 && !(description.StartsWith(',') && description.EndsWith(',')))
            return null;

        var day = ReadMeasureEffectiveDate(statement[(action.Index + action.Length)..].TrimEnd('.', ';'));
        var fact = CreateFact(article.ArticleId, article.Path!, index, ContinuedSecondment, holder, statement, effective == day ? day : null);
        return MeasureKey(fact, index, index, previous, person.Index == first.Index);
    }

    // Preserve the original holder of a shared legacy key, even if a partial
    // answer named the second person first. Never allocate by response order.
    private static JorfFact MeasureKey(JorfFact fact, int index, int header, IReadOnlyDictionary<string, string>? previous, bool first)
    {
        if (previous is not null && previous.TryGetValue("jorf:person:" + fact.Id, out var owner)
            ? owner.Equals(fact.PersonName, StringComparison.OrdinalIgnoreCase) : first)
            return fact;
        var key = fact.PersonName.Normalize().Replace('’', '\'').ToUpperInvariant();
        var identity = FormattableString.Invariant($"{fact.Id}\n{index}\n{header}\n{header}\n{key}");
        return fact with { Id = "jorf:fact:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) };
    }

    // Only legacy evidence lacks the actual numbered citations.
    internal static IEnumerable<(int Index, int Header)> CollectiveEntries(string? title, string[] lines) =>
        IsDelegation(title) ? ListEntries(lines) : CabinetEntries(lines);

    private static IEnumerable<(int Index, int Header)> ListEntries(string[] lines)
    {
        var header = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = CabinetLine(lines[i]);
            if (line.EndsWith(':'))
                header = i;
            else if (header >= 0)
            {
                var member = MeasureSubjects().Match(line);
                var listed = member.Success && ListPrefix().IsMatch(line.AsSpan(0, member.Index));
                if (listed)
                    yield return (i, header);
                if (!listed || line.EndsWith('.'))
                    header = -1;
            }
        }
    }

    [GeneratedRegex(@"(?:\A|, )(?:(?:à |pour )?qui|dont)\b|[:;!?]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SeparateAssertion();

    [GeneratedRegex(@"\b(?:ne|privée? de|(?:exclu|refusé|révoqué|retiré)e?|désignation|confirmation)\b|\bn['’](?-i:\p{Ll})" +
        @"|(?:\A|, )non\b" +
        @"|\b(?:sans|aucune?|ni|sauf|hormis|exception|exclusion)\b[^,;]*\b(?:délégation|pouvoirs?|habilitation|signature)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Reservation();

    [GeneratedRegex(@"\b" + NamePattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MeasureSubjects();

    [GeneratedRegex(@"\A(?:[0-9]+[.°] *|[-–] )?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ListPrefix();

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
