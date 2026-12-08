using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations
{
    public async Task<SenateHearingEdition> ReadCommissionMinutesAsync(Uri url, CancellationToken token)
    {
        if (!url.IsAbsoluteUri || !TryReadOfficialLink(Origin, url.AbsoluteUri, out _) || url.Fragment != "" ||
            !TryReadMinutesPath(url.AbsolutePath, out var week))
            throw new InvalidDataException("Le lien ne désigne pas un compte rendu officiel d’une commission du Sénat.");

        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, url, timeout.Token);
        using var page = await ParseAsync(bytes, timeout.Token);
        var canonical = page.QuerySelectorAll("head link[rel='canonical']");
        if (canonical.Length > 0 && (canonical is not [var link] || link.GetAttribute("href") != url.AbsoluteUri) ||
            page.QuerySelectorAll("header h1.page-title") is not [var heading] ||
            !Text(heading).StartsWith("COMPTES RENDUS ", StringComparison.OrdinalIgnoreCase) ||
            page.QuerySelectorAll("head title") is not [var title] || Text(title).Length is 0 or > 500 ||
            page.QuerySelectorAll(".page-content > .container") is not [var content] ||
            content.QuerySelectorAll(":scope > ul.list-links") is not [var contents])
            throw new InvalidDataException("Le compte rendu de la commission du Sénat est introuvable.");

        var (affiliations, explicitlyCorrected) = ReadMinutesAffiliations(page, content, contents, url, week, timeout.Token);
        var scope = $"commission-minutes:{url.AbsolutePath["/compte-rendu-commissions/".Length..]}";
        if (affiliations.Count == 0 && !explicitlyCorrected)
            return new SenateHearingEdition(scope, null);

        // The weekly catalogue date identifies the document. Its dated meeting headings identify the hearings.
        var titleText = Text(title);
        var document = SenateDocument(scope, (titleText, week), titleText, url, bytes);
        return new SenateHearingEdition(scope, BuildSnapshot(scope, document, url, url, affiliations, depositedOn: null));
    }

    private static (List<Affiliation> Affiliations, bool ExplicitlyCorrected) ReadMinutesAffiliations(
        IDocument page, IElement content, IElement contents,
        Uri url, DateOnly week, CancellationToken token)
    {
        var officialAnchors = page.QuerySelectorAll("[id], a[name]")
            .SelectMany(element => new[] { element.Id, element.GetAttribute("name") }
                .OfType<string>().Distinct(StringComparer.Ordinal))
            .ToLookup(anchor => anchor, StringComparer.Ordinal);
        var toc = contents.QuerySelectorAll("li > a[href]").ToLookup(link => link.GetAttribute("href"), StringComparer.Ordinal);
        var affiliations = new List<Affiliation>();
        DateOnly? date = null;
        IElement? dateEntry = null;
        string? witness = null;
        Affiliation? headingClaim = null;
        var heard = false;
        var nonCurrentRole = false;
        var correctedHearing = false;
        var explicitlyCorrected = false;
        var statements = new Dictionary<(string Organization, string Role), Affiliation>();

        foreach (var block in content.QuerySelectorAll("h1, h2, h3, h4, h5, h6, p"))
        {
            token.ThrowIfCancellationRequested();
            if (block.ParentElement != content && (block.ParentElement is not { LocalName: "div" } indent ||
                indent.ParentElement != content || !indent.ClassList.Contains("sh_indent")))
                continue;

            if (block.LocalName != "p")
            {
                FinishHearing();
                var heading = Text(block);
                if (block.LocalName is "h1" or "h2")
                {
                    date = block.LocalName == "h2" && ReadMinutesDate(heading, week) is { } hearingOn ? hearingOn : null;
                    dateEntry = date.HasValue ? ReadTocLink(block, heading) : null;
                }
                else if (block.LocalName == "h3" && date is { } hearingOn && dateEntry is not null &&
                    ReadTocLink(block, heading) is { } hearingEntry &&
                    hearingEntry.ParentElement?.ParentElement?.ParentElement == dateEntry.ParentElement &&
                    ReadMinutesSubject(heading) is { } subject)
                {
                    witness = ObservationNames.Normalize(subject.Name);
                    var reference = new Uri(url, hearingEntry.GetAttribute("href")!);
                    correctedHearing = HasExplicitFormerRole(subject.Name, subject.Role, hearingOn, reference);
                    nonCurrentRole = correctedHearing;
                    headingClaim = ReadMinutesClaim(subject.Name, subject.Role, hearingOn, reference);
                }
                continue;
            }

            if (witness is null || date is not { } on || ReadMinutesStatement(block) is not { } statement ||
                ObservationNames.Normalize(statement.Name) != witness)
                continue;

            var statementNonCurrent = statement.Role is { } role && NonCurrentMinutesRole().IsMatch(role);
            nonCurrentRole |= statementNonCurrent;
            if (ReadAnchor(block) is not { } anchor || !MinutesParagraphAnchor().IsMatch(anchor))
                continue;

            heard = true;
            var statementReference = new Uri(url, $"#{anchor}");
            if (statementNonCurrent)
            {
                correctedHearing |= HasExplicitFormerRole(statement.Name, statement.Role, on, statementReference);
                continue;
            }
            if (ReadMinutesClaim(statement.Name, statement.Role, on, statementReference) is { } claim)
                statements.TryAdd(ClaimKey(claim), claim);
        }
        FinishHearing();
        return (affiliations, explicitlyCorrected);

        string? ReadAnchor(IElement element)
        {
            var anchor = element.Id is { Length: > 0 } id ? id :
                element.PreviousElementSibling is { LocalName: "a" } marker && !marker.HasAttribute("href") &&
                Text(marker).Length == 0 ? marker.GetAttribute("name") ?? marker.Id : null;
            return anchor is { Length: > 0 } && officialAnchors[anchor].Count() == 1 ? anchor : null;
        }

        IElement? ReadTocLink(IElement block, string label)
        {
            if (ReadAnchor(block) is not { } anchor || !AppendixAnchor().IsMatch($"#{anchor}"))
                return null;
            return toc[$"#{anchor}"].Take(2).ToArray() is [var link] && Text(link) == label ? link : null;
        }

        void FinishHearing()
        {
            explicitlyCorrected |= heard && correctedHearing;
            if (heard && !nonCurrentRole)
            {
                if (headingClaim is not null)
                    statements.TryAdd(ClaimKey(headingClaim), headingClaim);
                if (statements.Count == 1)
                    affiliations.Add(statements.Values.Single());
            }
            witness = null;
            headingClaim = null;
            heard = false;
            nonCurrentRole = false;
            correctedHearing = false;
            statements.Clear();
        }

        static (string Organization, string Role) ClaimKey(Affiliation claim) =>
            (ObservationNames.Normalize(claim.Organization), ObservationNames.Normalize(claim.Role));
    }

    private static DateOnly? ReadMinutesDate(string heading, DateOnly week)
    {
        var normalized = heading.Replace("1er ", "1 ", StringComparison.OrdinalIgnoreCase);
        return DateOnly.TryParseExact(normalized, "dddd d MMMM yyyy", French, DateTimeStyles.None, out var date) &&
            date.DayNumber - week.DayNumber is >= 0 and < 7 ? date : null;
    }

    private static (string Name, string? Role)? ReadMinutesSubject(string heading)
    {
        var hearing = MinutesHearingHeading().Match(heading);
        if (!hearing.Success)
            return null;

        var subject = hearing.Groups["subject"].Value;
        var separator = subject.IndexOf(" - ", StringComparison.Ordinal);
        if (separator >= 0)
        {
            var organization = MinutesArticle().Replace(subject[..separator], "", 1);
            if (ReadOrganization(organization) is null || MinutesSalutation().IsMatch(organization))
                return null;
            subject = subject[(separator + 3)..];
        }
        var named = ReadMinutesNameAndRole(subject);
        return !NonCurrentMinutesRole().IsMatch(heading) ||
            named is { Role: { } description } && FormerMinutesRole().IsMatch(description) ? named : null;
    }

    private static (string Name, string? Role)? ReadMinutesStatement(IElement paragraph)
    {
        if (paragraph.ChildNodes.FirstOrDefault(node => Text(node).Length > 0) is not
            IElement { LocalName: "strong" or "b", ChildElementCount: 0 } label)
            return null;

        var title = Text(label);
        var paragraphText = Text(paragraph);
        if (!paragraphText.StartsWith(title, StringComparison.Ordinal))
            return null;
        var inside = MinutesStatementEnd().Match(title);
        if (inside.Success && paragraphText.Length > title.Length)
            title = title[..inside.Index];
        else if (!MinutesStatementStart().IsMatch(title.EndsWith('.')
            ? paragraphText[(title.Length - 1)..] : paragraphText[title.Length..]))
            return null;
        else
            title = title.TrimEnd('.');

        return ReadMinutesNameAndRole(title);
    }

    private static (string Name, string? Role)? ReadMinutesNameAndRole(string label)
    {
        var witness = WitnessLine().Match(label);
        if (witness.Success)
        {
            var role = witness.Groups["role"].Value;
            return MinutesSalutation().IsMatch(role) || role.Contains(',') && !NonCurrentMinutesRole().IsMatch(role)
                ? null : (witness.Groups["name"].Value, role);
        }
        var name = InlineName().Match(label);
        return name.Success && name.Groups["salutation"].Value is "M." or "Mme"
            ? (name.Groups["name"].Value, null) : null;
    }

    private static Affiliation? ReadMinutesClaim(string name, string? description, DateOnly date, Uri anchor)
    {
        if (description is null || description.Contains(',') || NonCurrentMinutesRole().IsMatch(description))
            return null;

        var separators = MinutesRoleOrganizationSeparator().Matches(description);
        if (separators is not [var separator] || ReadRole(description[..separator.Index]) is not { } role)
            return null;

        var label = description[(separator.Index + separator.Length)..];
        return ReadOrganization(label) is { } organization && !JoinedDatedOrganizations().IsMatch(organization) &&
            !GenericDatedOrganization().IsMatch(organization) && DatedOrganizationLabel().IsMatch(organization) &&
            !MinutesOrganizationQualifier().IsMatch(organization)
            ? new Affiliation(organization, name, role, 0, date, anchor) : null;
    }

    private static bool HasExplicitFormerRole(string name, string? description, DateOnly date, Uri anchor) =>
        description is not null && FormerMinutesRole().Match(description) is { Success: true } former &&
        ReadMinutesClaim(name, former.Groups["role"].Value, date, anchor) is not null;

    private static bool TryReadMinutesPath(string path, out DateOnly week) =>
        DateOnly.TryParseExact(MinutesPath().Match(path).Groups["week"].Value, "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out week);

    [GeneratedRegex(@"\A/compte-rendu-commissions/(?<week>[0-9]{8})/[a-z0-9][a-z0-9_-]{0,99}\.html\z")]
    private static partial Regex MinutesPath();

    [GeneratedRegex(@"\Apar[0-9]{1,6}\z")]
    private static partial Regex MinutesParagraphAnchor();

    [GeneratedRegex(@"\AAudition (?:de |d['’]|du |des )(?<subject>.+)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MinutesHearingHeading();

    [GeneratedRegex(@"\A(?:la |le |les |l['’])", RegexOptions.CultureInvariant)]
    private static partial Regex MinutesArticle();

    [GeneratedRegex(@"\b(?:M\.|MM\.|Mme\.?|Mmes) ", RegexOptions.CultureInvariant)]
    private static partial Regex MinutesSalutation();

    [GeneratedRegex(@"\b(?:ancien(?:ne)?s?|ex[-‐‑]\p{L}+|candidat(?:e|ure)?s?|pressenti(?:e)?s?|sortant(?:e)?s?|futur(?:e)?s?|nomination|désignation)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NonCurrentMinutesRole();

    [GeneratedRegex(@"\A(?:ancien(?:ne)? |ex[-‐‑])(?<role>[^,]+)(?:, .+)?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex FormerMinutesRole();

    [GeneratedRegex(@"\b(?:en charge d(?:e|['’])|en visioconférence|à titre|par intérim|depuis|jusqu['’])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MinutesOrganizationQualifier();

    [GeneratedRegex(@" \b(?:à|au|aux|chez|de|du|des) (?:la |le |les |l['’])?(?=\p{Lu})| d['’](?=\p{Lu})",
        RegexOptions.CultureInvariant)]
    private static partial Regex MinutesRoleOrganizationSeparator();

    [GeneratedRegex(@"\s*\.\s*[-–—]\z")]
    private static partial Regex MinutesStatementEnd();

    [GeneratedRegex(@"\A\s*\.\s*[-–—] ")]
    private static partial Regex MinutesStatementStart();
}
