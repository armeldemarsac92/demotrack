using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations
{
    private const string DatedOrganizationType =
        @"agence|association|centre|collectivité|comité|commission|conseil|direction|entreprise|établissement|fédération|fondation|groupe|hôpital|institut|ministère|observatoire|organisation|région|service|société|syndicat|union|université";
    private const string OrganizationArticle = @"(?:(?:l['’]|(?:la|le|les) ))?";

    private static bool DatedWitnessesHeading(string title) =>
        title.Equals("liste des personnes auditionnées", StringComparison.OrdinalIgnoreCase);

    private static List<Affiliation> ReadDatedWitnesses(
        IElement heading, DateOnly depositedOn, CancellationToken token)
    {
        var affiliations = new List<Affiliation>();
        string? organization = null;
        DateOnly? hearingOn = null;
        var paragraph = 0;
        for (var block = heading.NextElementSibling; block is not null; block = block.NextElementSibling)
        {
            token.ThrowIfCancellationRequested();
            if (block.LocalName is "nav" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
                break;

            var text = Text(block);
            if (ContributionLabel().IsMatch(text))
                break;
            if (block.LocalName == "p")
                paragraph++;
            if (block.LocalName != "p" || block.QuerySelector("a[href], br") is not null)
            {
                organization = null;
                hearingOn = null;
                continue;
            }

            if (block.FirstElementChild is { LocalName: "strong", ChildElementCount: 0 } label &&
                block.ChildElementCount == 1 && text == Text(label))
            {
                var separator = text.IndexOf(" - ", StringComparison.Ordinal);
                var candidate = separator < 0 ? "" : text[(separator + 3)..];
                hearingOn = separator < 0 ? null : ParseHearingDate(text[..separator], depositedOn);
                organization = hearingOn.HasValue && !candidate.Contains(" - ", StringComparison.Ordinal) &&
                    DatedOrganizationLabel().IsMatch(candidate) && !GenericDatedOrganization().IsMatch(candidate) &&
                    !JoinedDatedOrganizations().IsMatch(candidate)
                    ? ReadOrganization(candidate) : null;
                continue;
            }

            if (organization is not null && hearingOn is { } date &&
                ReadDatedWitness(block, text, organization, date, paragraph) is { } witness)
            {
                affiliations.Add(witness);
                continue;
            }

            organization = null;
            hearingOn = null;
        }

        return affiliations;
    }

    private static Affiliation? ReadDatedWitness(IElement block, string text, string organization,
        DateOnly hearingOn, int paragraph)
    {
        if (block.ChildElementCount < 2 || block.FirstElementChild is not { LocalName: "strong", ChildElementCount: > 0 } bold ||
            !bold.Children.All(fragment => fragment is { LocalName: "em", ChildElementCount: 0 }) ||
            bold.ChildNodes.OfType<IText>().Any(node => !string.IsNullOrWhiteSpace(node.TextContent) &&
                (node.PreviousSibling != bold.LastElementChild || Text(node) != ",")) ||
            !block.Children.Skip(1).All(fragment => fragment.LocalName == "em" &&
                fragment.Children.All(child => child.LocalName == "strong" && child.ChildElementCount == 0 &&
                    string.IsNullOrWhiteSpace(child.TextContent))) ||
            block.ChildNodes.OfType<IText>().Any(node => !string.IsNullOrWhiteSpace(node.TextContent)))
            return null;

        var nameText = Text(bold);
        if (!nameText.StartsWith("- ", StringComparison.Ordinal) || !text.StartsWith(nameText, StringComparison.Ordinal))
            return null;

        var roleText = text[nameText.Length..].TrimStart();
        if (nameText.EndsWith(','))
            nameText = nameText[..^1].TrimEnd();
        else if (roleText.StartsWith(','))
            roleText = roleText[1..].TrimStart();
        else
            return null;

        var witness = WitnessLine().Match($"{nameText}, {roleText}");
        if (!witness.Success)
            return null;

        var role = ReadRole(witness.Groups["role"].Value);
        return role is not null && DatedWitnessRole().IsMatch(role)
            ? new Affiliation(organization, witness.Groups["name"].Value, role, paragraph, hearingOn)
            : null;
    }

    [GeneratedRegex(@"\A" + OrganizationArticle + "(?:" + DatedOrganizationType + @") .+\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatedOrganizationLabel();

    [GeneratedRegex(@"\b(?:et|ou) (?!(?:de |d['’]|du |des |à |au |aux |pour ))|\b(?:et|ou) (?:de |d['’]|du |des |à |au |aux |pour )" +
        OrganizationArticle + "(?:" + DatedOrganizationType + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinedDatedOrganizations();

    [GeneratedRegex(@"\A(?:(?:la|le|les) )?groupe de travail\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericDatedOrganization();

    // These descriptions identify a position or a function without naming another employer.
    [GeneratedRegex(@"\A(?:" +
        @"(?:président(?:e)?|vice[‐‑-]président(?:e)?|direct(?:eur|rice)|secrétaire|délégué(?:e)?)" +
        @"(?: général(?:e)?| national(?:e)?| adjoint(?:e)?)?|" +
        @"(?:direct(?:eur|rice)|chargé(?:e)?|responsable) (?:des affaires (?:publiques(?: et européennes?)?|institutionnelles|juridiques|réglementaires|européennes)|des relations institutionnelles)|" +
        @"direct(?:eur|rice) juridique(?: et des affaires institutionnelles)?|chargé(?:e)? d['’]études? relations institutionnelles|" +
        @"chef(?:fe)? de département|adjoint(?:e)? au direct(?:eur|rice))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatedWitnessRole();
}
