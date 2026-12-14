using System.Text.RegularExpressions;
using Demotrack.Ingestion;
using static Demotrack.Canonical.ObservationNames;

namespace Demotrack.Canonical.Ingestion;

internal static partial class CabinetMandates
{
    // One decoding of the archived article. Retain the wording behind the matching keys.
    public static Observation[] Appointment(JorfCabinetArticle article, DocumentApproval? capture = null,
        string? decisionId = null)
    {
        if ((capture is null) != (decisionId is null) || decisionId is not null && string.IsNullOrWhiteSpace(decisionId) ||
            article.Read() is not { } act)
            return [];

        var office = act.AuthorityRole[3..];
        var male = act.AuthorityRole.StartsWith("Le ", StringComparison.Ordinal);
        var authorities = new[]
        {
            Office(act.AuthorityRole), Named(male, act.Signatory, office), Named(male, act.Signatory, act.Portfolio)
        }.Distinct().ToArray();
        var mandate = new MandateEvidence(MandateBasis.Appointment, Role(act.Role), authorities);
        var key = article.TextId + "#" + article.ArticleId;
        var id = $"{key}:{act.Segment}";
        var holder = id + ":person";
        var organization = id + ":office";
        var statement = string.Join('\n', new[] { article.ContextLocator, article.ContextExcerpt, article.Locator, article.Excerpt }
            .Where(s => s is not null));
        var authority = string.Join('\n', article.Title, article.AuthorityLocator, article.AuthorityExcerpt,
            article.SignatureLocator, article.SignatureExcerpt);
        CapturedStatement? proof = null;
        if (capture is not null)
        {
            // The archive supplies the visa and signature. Match the article to its own numbered passages.
            List<RawCitation> citations = [new(1, article.Title), new(act.Segment + 1, article.Excerpt)];
            if (article.ContextExcerpt is { } heading)
                citations.Add(new(act.HeadingSegment + 1, heading));
            proof = new(capture, ["document:" + article.ArticleId, "document:" + article.TextId],
                citations.ToArray());
        }
        ObservationEvidence Evidence(string name, string locator) =>
            new(name, locator, "official_decision", article.PublishedOn, [key], SourceRecordId: article.ArticleId, Capture: proof,
                WithdrawalAliases: proof is null ? null : ["jorf:decision:" + decisionId, "jorf:person:" + decisionId]);

        return [
            new PersonObservation(Evidence(holder, statement), holder, "", article.SubjectName),
            new OrganizationObservation(Evidence(organization, authority), organization,
                "Cabinet " + (male ? "du " : "de la ") + office,
                "documented_organization", "public", null, [], []),
            new PositionObservation(Evidence(id, statement + "\n" + authority), holder, organization,
                act.Role, "ministerial_cabinet", "unknown", article.EffectiveOn, Mandate: mandate)
        ];
    }

    public static MandateEvidence? Exercise(string title, string cabinet)
    {
        var named = NamedOffice().Match(cabinet.Trim());
        string authority;
        if (named.Success)
        {
            var pronoun = named.Groups["pronoun"];
            if (pronoun.Success && pronoun.Value.Equals("elle", StringComparison.OrdinalIgnoreCase) !=
                named.Groups["minister"].Value.Equals("Madame", StringComparison.OrdinalIgnoreCase))
                return null;
            authority = Named(named.Groups["minister"].Value.Equals("Monsieur", StringComparison.OrdinalIgnoreCase),
                named.Groups["name"].Value, named.Groups["office"].Value);
        }
        else if (OfficeTitle().Match(cabinet.Trim()) is { Success: true } office)
        {
            authority = Office((office.Groups["masculine"].Success ? "Le " : "La ") + office.Groups["office"].Value);
        }
        else
            return null;

        var role = Normalize(title);
        var organization = Normalize(cabinet);
        var suffix = " au sein du " + organization;
        if (role.EndsWith(suffix, StringComparison.Ordinal))
            role = role[..^suffix.Length];
        else if (role.EndsWith(" du " + organization, StringComparison.Ordinal) ||
                 role.EndsWith(" de " + organization, StringComparison.Ordinal))
            role = role[..^organization.Length] + "cabinet";
        return new(MandateBasis.Exercise, Role(role), [authority]);
    }

    private static string Named(bool male, string name, string office) =>
        string.Join('|', male ? "Le" : "La", string.Join(' ', name.Trim().Normalize().Replace('’', '\'').Replace('‐', '-').Replace('‑', '-')
            .ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), Office(office));

    private static string Office(string office) =>
        SharedArticle().Replace(Normalize(office), "entre les $1 et les $2");

    private static string Role(string title)
    {
        var role = Normalize(title);
        if (role is "directeur de cabinet" or "directrice de cabinet" or "directeur du cabinet" or "directrice du cabinet")
            return "directeur de cabinet";
        role = Chief().Replace(role, "$1 de cabinet");
        role = Parliamentary().Replace(role, "$1 et elus");
        return Remit().Replace(role, "$1 en charge ");
    }

    [GeneratedRegex(@"\Acabinet de (?<minister>Monsieur|Madame) (?<name>[^,;]+), (?:alors|lorsqu['’](?<pronoun>elle|il) était) (?<office>[^;]+)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex NamedOffice();

    [GeneratedRegex(@"\Acabinet\s+(?:(?<masculine>du)|de\s+la)\s+(?<office>.+)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex OfficeTitle();

    [GeneratedRegex(@"\bentre les (\p{L}+) et (?:les )?((?!les\b)\p{L}+)\b", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SharedArticle();

    [GeneratedRegex(@"\A(chef(?:fe)?(?: adjoint(?:e)?)?) du cabinet\z")]
    private static partial Regex Chief();

    [GeneratedRegex(@"\A(conseill(?:er|ere) parlementaire) et elue?s?\z")]
    private static partial Regex Parliamentary();

    [GeneratedRegex(@"\A(chef(?:fe)? de cabinet|conseiller(?: special| technique)?|conseillere(?: speciale| technique)?) (?:en charge|chargee?) (?=d(?:e |u |es | ))")]
    private static partial Regex Remit();
}
