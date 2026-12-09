using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class HatvpMobilityOpinionConnector
{
    private const string EditorialCabinetTitle = @"rédact(?:eur|rice)";
    private const string ContinuedCabinetTitle = $@"(?:{CabinetTitle}|{EditorialCabinetTitle})";
    private const string ContinuedMinisterCabinet = $@"(?<cabinet>cabinet (?<article>du|de la) " +
        $@"(?:ministre (?<portfolio>{ReferringPortfolio})|ministre délégué(?<delegated>e?) auprès " +
        $@"(?:du Premier ministre|de la Première ministre), chargé\k<delegated> (?<portfolio>{ReferringPortfolio})))";

    private static bool CanContinueApplicantFrom(HatvpFormerOffice antecedent) =>
        antecedent.Kind == "parliamentary_collaboration" ||
        (antecedent.Kind == "ministerial_cabinet" && (HasCompleteCabinetAuthority(antecedent) ||
            IsUnqualifiedContinuedCabinet(ContinuedCabinetAuthority().Match(antecedent.Organization))));

    private static HatvpFormerOffice? ReadContinuedCabinetAssignment(string period, string statement,
        HatvpFormerOffice antecedent, DateOnly opinionOn, string locator)
    {
        var assignment = ContinuedCabinetAssignment().Match(statement);
        if (!IsUnqualifiedContinuedCabinet(assignment))
            return null;

        var title = assignment.Groups["title"].Value;
        if (assignment.Groups["same"].Success)
        {
            if (antecedent.Kind != "ministerial_cabinet")
                return null;

            var attribution = " au sein du " + antecedent.Organization;
            title = antecedent.Title.EndsWith(attribution, StringComparison.OrdinalIgnoreCase)
                ? antecedent.Title[..^attribution.Length] : antecedent.Title;
            if (!BareCabinetTitle().IsMatch(title))
                return null;
        }

        return ReadOffice($"{title} au sein du {assignment.Groups["cabinet"].Value} {period}",
            opinionOn, locator, out _) is { StartsOn.Precision: "day", EndsOn.Precision: "day" } office &&
            antecedent.EndsOn is { Precision: "day" } end && end.Value < office.StartsOn.Value
            ? office with { Title = title }
            : null;
    }

    private static bool IsUnqualifiedContinuedCabinet(Match assignment) =>
        assignment.Success && IsUnqualifiedCabinetPortfolio(assignment.Groups["portfolio"].Value) &&
        (assignment.Groups["delegated"] is not { Success: true } delegated || (delegated.Length != 0) ==
            assignment.Groups["article"].Value.Equals("de la", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex($@"\A(?:{OfficeVerb} {OfficeNoun} (?<title>{ContinuedCabinetTitle})|(?<same>a exercé les mêmes fonctions)) " +
        $@"au sein du {ContinuedMinisterCabinet}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ContinuedCabinetAssignment();

    [GeneratedRegex($@"\A{ContinuedMinisterCabinet}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ContinuedCabinetAuthority();

    [GeneratedRegex($@"\A{EditorialCabinetTitle} au sein du (?<organization>{ContinuedMinisterCabinet})\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex EditorialCabinetAssignment();

    [GeneratedRegex($@"\A{ContinuedCabinetTitle}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex BareCabinetTitle();
}
