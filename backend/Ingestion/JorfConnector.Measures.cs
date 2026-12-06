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
                !AdditionalSentence().IsMatch(memberClause))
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
        @"(?:, (?<description>[^.;:!?]+),)? est maintenu(?:e)? (?:dans la position de|en position de|en) détachement\b" +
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
