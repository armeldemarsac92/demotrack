using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class HatvpMobilityOpinionConnector
{
    private static HatvpFormerOffice? ReadEarlierReferringOffice(Match authority, string apposition, DateOnly opinionOn, string locator)
    {
        var references = AttachedReferences().Match(apposition);
        var job = EarlierReferringOfficeApposition().Match(references.Success ? apposition[..references.Index] : apposition);
        if (!job.Success)
            return null;

        var feminine = authority.Groups["article"].Value.Equals("La", StringComparison.OrdinalIgnoreCase);
        var femalePronoun = job.Groups["pronoun"].Value.Equals("elle", StringComparison.OrdinalIgnoreCase);
        var title = job.Groups["title"].Value;
        var portfolio = job.Groups["portfolio"].Value;
        if (feminine != femalePronoun || MultipleOfficeTitles().IsMatch(title) || PortfolioContinuation().IsMatch(title) ||
            OtherEarlierReferringOfficeContext().IsMatch(title) || OtherReferringCabinetAttribution().IsMatch(portfolio) ||
            PortfolioContinuation().IsMatch(portfolio) || EarlierPortfolioQualification().IsMatch(portfolio))
            return null;

        var article = feminine ? "de la" : "du";
        var period = job.Groups["period"].Value;
        return ReadOffice($"{title} au sein du cabinet {article} ministre {portfolio}, {period}{references.Value}",
            opinionOn, locator, out _) is { } cabinet ? cabinet with { Title = title } : null;
    }

    [GeneratedRegex($@"\A, (?<title>(?:conseill(?:er|ère) (?:{AppointmentAdviserDuty}|{PortfolioWord})|{CabinetTitle})" +
        $@"(?:, chargé(?:e)? (?:de |des |du |d'|aux? |à la |à l'){PortfolioWord}(?: {PortfolioWord}){{0,22}})?) " +
        $@"au sein de son cabinet lorsqu'(?<pronoun>elle|il) était ministre (?<portfolio>{ReferringPortfolio}), " +
        $@"(?<period>{ExactCabinetPeriod})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EarlierReferringOfficeApposition();

    [GeneratedRegex(@"\b(?:au sein|auprès|chez|pour le compte|du maire|de la maire|cabinet|ministre|" +
        @"fonctions?|postes?|emplois?|jamais|pressenti(?:e)?|non|mais|sans|seulement)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OtherEarlierReferringOfficeContext();

    [GeneratedRegex(@"\b(?:en (?:déplacement|visite|mission|fonction)|à l'étranger|à (?:ce titre|titre)|par intérim|après|avant|depuis|lors de|pendant|durant)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EarlierPortfolioQualification();
}
