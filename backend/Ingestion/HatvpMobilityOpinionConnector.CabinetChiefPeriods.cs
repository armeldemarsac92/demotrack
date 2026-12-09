using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class HatvpMobilityOpinionConnector
{
    private const string CabinetTitleWord = $@"(?:{PortfolioWord}|(?-i:{NamePart}))";
    private const string CabinetPortfolioPart = $@"{PortfolioPreposition}{CabinetTitleWord}(?: {CabinetTitleWord}){{0,13}}";
    private const string CabinetPortfolio = $@"{CabinetPortfolioPart}(?:(?:,| et) {CabinetPortfolioPart}){{0,6}}";
    private const string ChiefOfCabinet = $@"{Chief} (?:du|de) cabinet";

    private static (HatvpFormerOffice First, HatvpFormerOffice Second)? ReadSuccessiveCabinetChiefs(
        string statement, DateOnly opinionOn, string locator, string introduction,
        IReadOnlyList<HatvpFormerOffice> precedingOffices, bool preserveComposite = true)
    {
        var terms = SuccessiveCabinetChiefs().Match(statement);
        if (!terms.Success)
            return null;

        var firstMinister = terms.Groups["firstMinister"].Value;
        var firstPortfolio = terms.Groups["firstPortfolio"].Value;
        var firstTitle = terms.Groups["firstTitle"].Value;
        var change = terms.Groups["change"].Value;
        var sameCabinet = terms.Groups["sameChief"].Success;
        var secondMinister = sameCabinet ? firstMinister : terms.Groups["secondMinister"].Value;
        var secondPortfolio = sameCabinet ? firstPortfolio : terms.Groups["secondPortfolio"].Value;
        var remit = terms.Groups["remit"].Value;
        if (!IsUnqualifiedCabinetPortfolio(firstPortfolio) || !IsUnqualifiedCabinetPortfolio(secondPortfolio) ||
            (change.StartsWith("devenu", StringComparison.OrdinalIgnoreCase) &&
                change.EndsWith("e", StringComparison.OrdinalIgnoreCase) != firstMinister.StartsWith("Madame ", StringComparison.OrdinalIgnoreCase)) ||
            MultipleOfficeTitles().IsMatch(remit) || OtherActivity().IsMatch(remit) || OtherMove().IsMatch(remit) ||
            PortfolioContinuation().IsMatch(remit))
            return null;

        var secondTitle = sameCabinet ? terms.Groups["sameChief"].Value + " du cabinet" + remit : terms.Groups["secondTitle"].Value;
        var first = ReadCabinetChief(firstTitle, firstMinister, firstPortfolio, terms.Groups["firstPeriod"].Value,
            opinionOn, $"{locator}, proposition 1", introduction, precedingOffices);
        var secondLocator = sameCabinet ? $"{locator}, propositions 1 et 2" : $"{locator}, proposition 2";
        var second = ReadCabinetChief(secondTitle, secondMinister, secondPortfolio, terms.Groups["secondPeriod"].Value,
            opinionOn, secondLocator, introduction, precedingOffices);
        var ordered = OrderedDayPreciseOffices(first, second);
        if (ordered is not { } offices || !preserveComposite)
            return ordered;

        var superseded = ReadOffice(statement, opinionOn, locator, out _, allowCompositeCabinet: true);
        return (offices.First with { SupersededComposite = superseded },
            offices.Second with { SupersededComposite = superseded });
    }

    private static HatvpFormerOffice? ReadCabinetChief(string title, string minister, string portfolio, string period,
        DateOnly opinionOn, string locator, string introduction, IReadOnlyList<HatvpFormerOffice> precedingOffices)
    {
        var abbreviated = AbbreviatedCabinetMinister().Match(minister);
        if (abbreviated.Success)
        {
            var matches = precedingOffices.Select(office => (Cabinet: FullCabinetMinister().Match(office.Organization), office.Locator))
                .Where(prior => prior.Cabinet.Success &&
                    prior.Cabinet.Groups["portfolio"].Value.Equals(portfolio, StringComparison.OrdinalIgnoreCase) &&
                    prior.Cabinet.Groups["honorific"].Value.Equals(abbreviated.Groups["honorific"].Value, StringComparison.OrdinalIgnoreCase) &&
                    prior.Cabinet.Groups["family"].Value.Equals(abbreviated.Groups["family"].Value, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(prior => prior.Cabinet.Groups["minister"].Value, StringComparer.OrdinalIgnoreCase)
                .Take(2)
                .ToArray();
            if (matches is [var prior] && !NamesCompetingPerson(introduction,
                Regex.Escape(prior.Cabinet.Groups["honorific"].Value), prior.Cabinet.Groups["given"].Value,
                prior.Cabinet.Groups["family"].Value))
            {
                minister = prior.Cabinet.Groups["minister"].Value;
                locator += $" ; {prior.Locator}";
            }
        }

        return ReadOffice($"{title} au sein du cabinet de {minister}, alors ministre {portfolio} {period}",
            opinionOn, locator, out _) is { } cabinet ? cabinet with { Title = title } : null;
    }

    private static bool IsUnqualifiedCabinetPortfolio(string portfolio) =>
        !OtherReferringCabinetAttribution().IsMatch(portfolio) && !PortfolioContinuation().IsMatch(portfolio) &&
        !EarlierPortfolioQualification().IsMatch(portfolio) && !CabinetPortfolioQualification().IsMatch(portfolio);

    private static bool HasCompleteCabinetAuthority(HatvpFormerOffice office) =>
        CompleteCabinetAuthority().Match(office.Organization) is { Success: true } match &&
        IsUnqualifiedCabinetPortfolio(match.Groups["portfolio"].Value);

    [GeneratedRegex($@"\A(?<firstPeriod>{ReferringCabinetPeriod}),? {OfficeVerb} {OfficeNoun} " +
        $@"(?<firstTitle>{ChiefOfCabinet}) de (?<firstMinister>{NamedMinister}), (?<change>alors|devenu(?:e)?) ministre (?<firstPortfolio>{CabinetPortfolio}),? " +
        $@"puis, (?<secondPeriod>{ReferringCabinetPeriod}), (?:celui|celles|les fonctions) de " +
        $@"(?:(?<sameChief>{Chief}) du même cabinet(?<remit>, chargé(?:e)? {CabinetPortfolio})?|" +
        $@"(?<secondTitle>{ChiefOfCabinet}) de (?<secondMinister>{NamedMinister}), alors ministre (?<secondPortfolio>{CabinetPortfolio}))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SuccessiveCabinetChiefs();

    [GeneratedRegex($@"\A(?<honorific>Madame|Monsieur) (?-i:(?<family>{ApplicantFamilyName}))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AbbreviatedCabinetMinister();

    [GeneratedRegex($@"\Acabinet de (?<minister>(?<honorific>Madame|Monsieur) (?-i:(?<given>{NamePart}) (?<family>{ApplicantFamilyName}))), " +
        $@"alors ministre (?<portfolio>{CabinetPortfolio})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FullCabinetMinister();

    [GeneratedRegex($@"\Acabinet (?:(?:du|de la) ministre|de {NamedMinister}, alors ministre) (?<portfolio>{CabinetPortfolio})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CompleteCabinetAuthority();

    [GeneratedRegex(@"\b(?:non|ni|mais|sans|seulement|sauf|excepté|il|elle|celle-ci|celui-ci|celle-là|celui-là|à défaut)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CabinetPortfolioQualification();
}
