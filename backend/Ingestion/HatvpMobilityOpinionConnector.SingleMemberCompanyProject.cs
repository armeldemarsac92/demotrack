using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class HatvpMobilityOpinionConnector
{
    private const string SingleMemberProjectCompanyName = $@"(?-i:\p{{Lu}}){OrganizationNameCharacters}{{0,108}}?[\p{{L}}\p{{M}}\p{{Nd}}]";
    private const string SingleMemberProjectCompanySuffix = @"(?: (?-i:SARL|EURL))?";

    private static bool IsUnqualifiedSingleMemberCompanyProject(Match match)
    {
        if (!match.Success)
            return false;

        var issuerName = match.Groups["name"].Value;
        var parent = match.Groups["parent"].Value;
        var title = match.Groups["title"].Value;
        var translation = match.Groups["translation"].Value;
        return !parent.Equals(issuerName, StringComparison.OrdinalIgnoreCase) &&
            !AmbiguousCompany().IsMatch(issuerName) && !AmbiguousCompany().IsMatch(parent) &&
            !GenericOrganizationName().IsMatch(issuerName) && !GenericOrganizationName().IsMatch(parent) &&
            !IsQualifiedSingleMemberProjectText(issuerName) && !IsQualifiedSingleMemberProjectText(parent) &&
            !IsQualifiedSingleMemberProjectText(title) && !IsQualifiedSingleMemberProjectText(translation) &&
            !MultipleOfficeTitles().IsMatch(title) && (translation.Length == 0 ||
                EnglishProjectTitle().IsMatch(translation) && !EnglishProjectQualification().IsMatch(translation));
    }

    private static bool IsQualifiedSingleMemberProjectText(string value) =>
        DescribedProjectQualification().IsMatch(value) || EmploymentQualification().IsMatch(value) ||
        MoveIntent().IsMatch(value) || OtherMove().IsMatch(value) || SingleMemberProjectQualification().IsMatch(value);

    [GeneratedRegex($@"\A(?<subject>{NamedMinister}) souhaite rejoindre l'(?<type>entreprise unipersonnelle à responsabilité limitée) \((?-i:EURL)\) " +
        $@"(?<company>(?<name>{SingleMemberProjectCompanyName}){SingleMemberProjectCompanySuffix}), " +
        $@"filiale française de la société (?<parent>{SingleMemberProjectCompanyName}){SingleMemberProjectCompanySuffix}, en qualité de " +
        @"(?<title>\p{L}[\p{L}\p{M}\p{Nd}' &-]{0,148}[\p{L}\p{M}\p{Nd}])" +
        @"(?: \(« (?<translation>[a-z]+(?:[ -][a-z]+){0,13}) »\))?\.\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PlannedSingleMemberCompanyProject();

    [GeneratedRegex($@"\A(?:SARL|EURL)\z|\b(?:avant|après|en parallèle|plutôt que|et non|en remplacement|par intérim|en (?:{Month}|{Year})|dès|d'ici)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SingleMemberProjectQualification();

    [GeneratedRegex(@"\A(?:[a-z]+[ -])*(?:director|officer|manager|head|lead|president|secretary|counsel|adviser|advisor|consultant|specialist|executive|associate)(?: (?:of|for) [a-z]+(?:[ -][a-z]+)*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EnglishProjectTitle();

    [GeneratedRegex(@"\b(?:or|then|if|unless|from|starting|after|before|since|until|at|as of|secondment|subject to|instead|temporary|pending|acting|interim|approval|conditional)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EnglishProjectQualification();
}
