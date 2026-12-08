using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Ingestion;

internal sealed record HatvpMobilityOpinion(string Sha256, DateTimeOffset CollectedAt, HatvpMobilitySubject? Subject,
    bool IsAvailable = true);
internal sealed record HatvpMobilitySubject(string GivenName, string FamilyName, HatvpFormerOffice[] Offices,
    HatvpPlannedMove? PlannedMove = null, HatvpDocumentedEmployment? Employment = null);
internal sealed record HatvpFormerOffice(string Title, string Organization, string Kind, string Locator,
    HatvpOfficeDate? StartsOn, HatvpOfficeDate? EndsOn, string[] References, bool HadCommaBeforePeriod = false);
internal sealed record HatvpOfficeDate(DateOnly Value, string Precision, string Raw);
internal sealed record HatvpPlannedMove(string Title, string Organization, string Locator, string? OrganizationType = null);
internal sealed record HatvpDocumentedEmployment(string Title, string Organization, string OrganizationType,
    HatvpOfficeDate StartsOn, string Locator);

internal sealed partial class HatvpMobilityOpinionConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "hatvp-mobility-opinions";
    private const int MaxPdfBytes = 4 * 1024 * 1024;
    private const int MaxPageCharacters = 40_000;
    private const string Month = "(?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre)";
    private const string Year = "[12][0-9]{3}";
    private const string CalendarDate = $@"(?:(?:[0-9]{{1,2}}(?:er)? )?{Month}(?: {Year})?|{Year})";
    private const string FullDate = $@"(?:[0-9]{{1,2}}|1er) {Month} {Year}";
    private const string Period = $@"(?:du|de) (?<start>{CalendarDate}) (?:au|à) (?<end>{CalendarDate})(?![\p{{L}}0-9])";
    private const string BetweenPeriod = $@"entre le (?<start>{FullDate}) et le (?<end>{FullDate})";
    private const string HeadingPurpose = @"(?:(?:à la|au projet de) (?:mobilité|reconversion) professionnelle)";
    private const string NamePart = @"\p{Lu}[\p{Ll}\p{M}]+(?:[-']\p{Lu}?[\p{Ll}\p{M}]+)*";
    private const string OfficeVerb = "(?:a (?:exercé|occupé)|exerçait|occupait)";
    private const string OfficeNoun = "(?:les fonctions|le poste|l'emploi) de";
    private const string Director = @"direct(?:eur|rice)(?:(?:-| )(?:adjoint(?:e)?|général(?:e)?))?";
    private const string Chief = @"chef(?:fe)?(?: adjoint(?:e)?)?";
    private const string CabinetTitle = $@"(?:conseill(?:er|ère)(?: spécia(?:l|le)| technique| politique| diplomatique| parlementaire)?|{Director}|{Chief}|chargé(?:e)? de mission|collaborat(?:eur|rice)|membre)";
    private const string Minister = @"(?:Premier ministre|ministre|secrétaire d'État)(?:(?: |, )[^;]+)?";
    private const string NamedMinister = $@"(?:Monsieur|Madame) (?-i:{NamePart}(?: (?:de |du |des |d')?{NamePart}){{0,3}})";
    private const string NamedCabinetAttribution = $@"\bcabinet de {NamedMinister}, alors (?=Premier ministre\b|ministre\b|secrétaire d'État\b)";
    private const string PortfolioWord = @"(?-i:[\p{Ll}\p{M}]+(?:[-'][\p{Ll}\p{M}]+)*)";
    private const string PortfolioPart = $@"(?:de l'|de (?:la )?|du |des |d'|aux? ){PortfolioWord}(?: {PortfolioWord}){{0,6}}";
    private const string Portfolio = $@"{PortfolioPart}(?:(?:,| et) {PortfolioPart}){{0,6}}";
    private const string Delegation = $@"auprès (?:du|de la) ministre {Portfolio}, chargé\k<gender> {Portfolio}";
    private const string CabinetQualifier = @"(?:(?!\b(?:Monsieur|Madame|assisté|accompagné)\b)[^;])+?";
    private const string CommissionerSector = @"(?:(?!\b(?:Monsieur|Madame|assisté(?:e)?|accompagné(?:e)?)\b)[^,;.!?])+";
    private const string HighCommissionerRole = $@"haut(?:e)?-commissaire (?:(?:au|aux|à) |en charge de |chargé(?:e)? (?:de|du|des) ){CommissionerSector}, délégué(?:e)? auprès (?:du|de la) (?<organization>ministre (?:(?:de|du|des|aux) |d'|chargé(?:e)? (?:de|du|des) ){CommissionerSector})";
    private const string OrganizationNameCharacters = @"[\p{L}\p{M}\p{Nd}' &-]";
    private const string PlannedOrganization = $@"(?<company>(?-i:\p{{Lu}}){OrganizationNameCharacters}{{1,119}})";
    private const string PlannedOrganizationType = @"(?:(?<type>société anonyme)(?: \(SA\))?|(?<type>société par actions simplifiée)(?: \(SAS\))?|(?<type>société)(?! (?:anonyme|par actions)\b))";
    private const string PlannedNamedOrganization = $@"(?<company>(?<type>(?-i:Fédération|Association)) (?<name>\p{{L}}{OrganizationNameCharacters}{{0,106}}[\p{{L}}\p{{M}}\p{{Nd}}]))";
    private const string PlannedTitle = @"(?<title>\p{L}[\p{L}\p{M}\p{Nd}' &-]{1,149})(?<scope> \(périmètre \p{L}[\p{L}\p{M}' -]{0,40}\))?";
    private const string JorfId = @"JORF(?:ARTI|TEXT)[0-9]{12}";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly Regex[] DatedOfficePatterns =
    [
        CaseInsensitive($@"\A(?<occupation>{OfficeVerb}),? {Period},? {OfficeNoun} (?<role>.+)\z"),
        CaseInsensitive($@"\A{Period},? (?<occupation>{OfficeVerb}) {OfficeNoun} (?<role>.+)\z"),
        CaseInsensitive($@"\A(?:(?:{OfficeVerb} {OfficeNoun}|a été) )?(?<role>.+?)(?<dateComma>,)? (?:{Period}|{BetweenPeriod})\z")
    ];

    public static bool IsOfficialPdf(Uri url) =>
        url is { Scheme: "https", IsDefaultPort: true, Host: "www.hatvp.fr", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0 } &&
        url.AbsolutePath.StartsWith("/wordpress/wp-content/uploads/", StringComparison.Ordinal) &&
        url.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<HatvpMobilityOpinion> ReadAsync(Uri url, string number, DateOnly opinionOn, CancellationToken token)
    {
        if (!IsOfficialPdf(url))
            throw new InvalidDataException("Le lien du catalogue ne désigne pas un PDF officiel de la HATVP.");

        var collectedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Source);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri != url)
            throw new InvalidDataException("Le lien de l’avis HATVP a été redirigé.");

        if (response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
            return new HatvpMobilityOpinion(Hash(Encoding.UTF8.GetBytes($"{url}:unavailable")), collectedAt, null, IsAvailable: false);

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/pdf")
            throw new InvalidDataException("La HATVP n’a pas renvoyé directement le PDF de l’avis.");

        await response.Content.LoadIntoBufferAsync(MaxPdfBytes, timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", Source));
        try
        {
            using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is < 1 or > 32)
                throw new InvalidDataException("La pagination de l’avis HATVP dépasse les limites de lecture.");

            var page = ContentOrderTextExtractor.GetText(pdf.GetPage(1), true);
            timeout.Token.ThrowIfCancellationRequested();
            return new HatvpMobilityOpinion(Hash(payload), collectedAt, Extract(page, number, opinionOn));
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException or RegexMatchTimeoutException)
        {
            throw new InvalidDataException("Le PDF de l’avis HATVP ne permet pas une lecture documentaire fiable.", error);
        }
    }

    internal static HatvpMobilitySubject? Extract(string page, string number, DateOnly opinionOn)
    {
        if (page.Length > MaxPageCharacters)
            throw new InvalidDataException("Le texte de la première page de l’avis HATVP dépasse les limites de lecture.");

        var text = Whitespace().Replace(page.Normalize(NormalizationForm.FormC).Replace('’', '\'').Replace('‑', '-'), " ").Trim();
        var heading = Heading().Match(text);
        if (!heading.Success || !NumberMatches(heading, number) || ReadDate(heading.Groups["date"].Value) is not { } date ||
            date.Precision != "day" || date.Value != opinionOn)
            return null;

        var introduction = Introduction().Match(text, heading.Index + heading.Length);
        if (!introduction.Success)
            return null;

        var given = heading.Groups["given"].Value;
        var family = heading.Groups["family"].Value;
        var honorificText = heading.Groups["honorific"].Value;
        var introductionText = introduction.Groups["body"].Value;
        var applicant = $"{honorificText} {given} {family}, ";
        if (introductionText.StartsWith(applicant, StringComparison.Ordinal) &&
            ApplicantApposition().Match(introductionText[applicant.Length..]) is { Success: true } applicantOffice &&
            ReadOffice(applicantOffice.Groups["role"].Value, opinionOn, "Page 1, paragraphe 1, phrase 1", out _) is { } publicOffice)
        {
            var requestedMove = RequestedMove().Match(introductionText[(applicant.Length + applicantOffice.Length)..]);
            var plannedMove = ReadPlannedMove(requestedMove, "Page 1, paragraphe 1, phrase 1");
            return new HatvpMobilitySubject(given, family, [publicOffice], plannedMove);
        }

        var honorific = Regex.Escape(honorificText);
        var namedSubject = CaseInsensitive($@"\b(?:sur |à )la mobilité professionnelle de {honorific} {Regex.Escape(given)} {Regex.Escape(family)}(?=,|\s|$)");
        var named = namedSubject.Matches(introductionText);
        if (named.Count != 1)
            return null;

        var roles = introductionText[(named[0].Index + named[0].Length)..];
        var interestedParty = honorificText == "Madame" ? "l'intéressée" : "l'intéressé";
        var namedApplicant = $@"{honorific} (?:{Regex.Escape(given)} )?{Regex.Escape(family)}";
        var fullApplicant = CaseInsensitive($@"\A{honorific} {Regex.Escape(given)} {Regex.Escape(family)}\z");
        var subject = $@"(?:{interestedParty}|{namedApplicant})";
        var exactApplicant = CaseInsensitive($@"\A{namedApplicant}\z");
        var explicitSubject = CaseInsensitive($@"\A(?:(?<period>{Period}),? )?(?<subject>{subject}) ");
        var offices = new List<HatvpFormerOffice>();
        var sentences = SentenceBoundary().Split(roles);
        int? lastApplicantOfficeSentence = null;
        var applicantRemainsSubject = true;
        var applicantBeforeLastSentence = false;
        for (var index = 0; index < sentences.Length; index++)
        {
            if (index == sentences.Length - 1)
                applicantBeforeLastSentence = applicantRemainsSubject;

            var clauses = ConsecutiveOffice().Split(sentences[index].Trim(' ', '.'));
            for (var clause = 0; clause < clauses.Length; clause++)
            {
                var statement = Previous().Replace(clauses[clause].Trim(), "");
                var namedParty = explicitSubject.Match(statement);
                if (namedParty.Success)
                {
                    if (!applicantRemainsSubject && !fullApplicant.IsMatch(namedParty.Groups["subject"].Value))
                        continue;

                    statement = statement[namedParty.Length..];
                    if (namedParty.Groups["period"] is { Success: true } period)
                        statement = period.Value + " " + statement;
                }
                else if (index == 0 && clause == 0 && InitialApposition().Match(statement) is { Success: true } apposition)
                {
                    statement = statement[apposition.Length..];
                }
                else
                {
                    applicantRemainsSubject = false;
                    continue;
                }

                var locator = $"Page 1, paragraphe 1, phrase {index + 1}";
                if (clauses.Length == 1 && ReadSuccessiveCabinetOffices(statement, opinionOn, locator) is { } cabinetOffices)
                {
                    offices.Add(cabinetOffices.First);
                    offices.Add(cabinetOffices.Second);
                    lastApplicantOfficeSentence = index;
                    applicantRemainsSubject = true;
                    continue;
                }

                if (clauses.Length > 1)
                    locator += $", proposition {clause + 1}";
                var office = ReadOffice(statement, opinionOn, locator, out var datedOfficeRole);
                if (office is not null)
                    offices.Add(office);

                if ((clauses.Length == 1 && office is not null) ||
                    (clause == 0 && index == sentences.Length - 2 && NamesApplicantInEarlierOffice(sentences[index], namedApplicant)))
                    lastApplicantOfficeSentence = index;

                // A dated office can establish continuity even if its title is outside the public office parser.
                var role = office?.Title;
                if (role is null && index == 0)
                    role = datedOfficeRole ?? IntroductoryOffice().Match(statement).Groups["role"].Value;
                applicantRemainsSubject = !string.IsNullOrEmpty(role) && !OtherActivity().IsMatch(role) && !MoveIntent().IsMatch(role) &&
                    !NamedPerson().IsMatch(CabinetMinisterAttribution().Replace(role, "", count: 1));
            }
        }

        if (offices.Count == 0)
            return null;

        HatvpPlannedMove? move = null;
        HatvpDocumentedEmployment? employment = null;
        if (!QuotedSpeech().IsMatch(introductionText))
        {
            var hasSecondParagraph = introduction.Groups["second"].Success;
            var secondStart = introduction.Index + introduction.Length;
            if (hasSecondParagraph && SecondParagraphEmployment().Match(text, secondStart) is { Success: true } employmentSentence)
            {
                var name = employmentSentence.Groups["subject"].Value;
                var continuation = EmploymentContinuation().Match(text, secondStart + employmentSentence.Length);
                var continuationSubject = continuation.Groups["subject"];
                if (continuation.Success && (!continuationSubject.Success || exactApplicant.IsMatch(continuationSubject.Value)
                        || continuationSubject.Value.Equals(interestedParty, StringComparison.OrdinalIgnoreCase))
                    && (fullApplicant.IsMatch(name) || (applicantRemainsSubject && exactApplicant.IsMatch(name))))
                    employment = ReadDocumentedEmployment(employmentSentence, opinionOn);
            }

            var secondParagraph = hasSecondParagraph ? SecondParagraph().Match(text, secondStart).Value : "";
            var secondProject = PlannedSentence().Match(secondParagraph);
            var secondSubject = secondProject.Groups["subject"].Value;
            var namesApplicant = exactApplicant.IsMatch(secondSubject);
            if (namesApplicant || secondSubject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase))
            {
                var anchored = applicantRemainsSubject && (namesApplicant || lastApplicantOfficeSentence == sentences.Length - 1);
                if (!MoveIntent().IsMatch(introductionText) &&
                    (fullApplicant.IsMatch(secondSubject) || anchored))
                    move = ReadPlannedMove(secondProject, "Page 1, paragraphe 2, phrase 1");
            }
            else if (!(hasSecondParagraph && SecondParagraphProjectOpening().IsMatch(text, secondStart)) &&
                !MoveIntent().IsMatch(string.Join(' ', sentences[..^1])))
            {
                var planned = PlannedSentence().Match(sentences[^1].Trim());
                var plannedSubject = planned.Groups["subject"].Value;
                if (fullApplicant.IsMatch(plannedSubject) || (applicantBeforeLastSentence && exactApplicant.IsMatch(plannedSubject)) ||
                    (plannedSubject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase) &&
                     lastApplicantOfficeSentence == sentences.Length - 2))
                    move = ReadPlannedMove(planned, $"Page 1, paragraphe 1, phrase {sentences.Length}");
            }
        }
        return new HatvpMobilitySubject(given, family, offices.ToArray(), move, employment);
    }

    private static HatvpDocumentedEmployment? ReadDocumentedEmployment(Match match, DateOnly opinionOn)
    {
        var title = match.Groups["title"].Value;
        var scopedTitle = title + match.Groups["scope"].Value;
        var employer = match.Groups["company"].Value;
        if (GenericPlannedTitle().IsMatch(title) || OtherMove().IsMatch(scopedTitle) || MoveIntent().IsMatch(scopedTitle)
            || AmbiguousCompany().IsMatch(employer) || QuotedSpeech().IsMatch(match.Value)
            || EmploymentQualification().IsMatch(match.Groups["sector"].Value)
            || ReadDate(match.Groups["start"].Value) is not { Precision: "month" } startsOn
            || ReadDate(match.Groups["prior"].Value) is not { Precision: "day" } priorOpinion
            || startsOn.Value > opinionOn || priorOpinion.Value >= opinionOn || priorOpinion.Value > LatestPossibleDate(startsOn))
        {
            return null;
        }

        return new HatvpDocumentedEmployment(scopedTitle, employer,
            match.Groups["type"].Value.ToLowerInvariant(), startsOn, "Page 1, paragraphe 2, phrase 1");
    }

    private static bool NamesApplicantInEarlierOffice(string sentence, string applicantPattern)
    {
        const string clause = @"[^,.;!?]{1,150}";
        var statement = Previous().Replace(sentence.Trim(), "");
        var offices = $@"{OfficeNoun} {clause}, {Period}(?:, puis,? {Period}, (?:celles|celui) (?:de |d'){clause})?";
        var namedOffice = CaseInsensitive($@"\A{applicantPattern} {OfficeVerb}, (?<description>au sein (?:de |du |des |d'){clause}, {offices})\z")
            .Match(statement);
        return namedOffice.Success && !NamedPerson().IsMatch(namedOffice.Groups["description"].Value);
    }

    private static (HatvpFormerOffice First, HatvpFormerOffice Second)? ReadSuccessiveCabinetOffices(
        string statement, DateOnly opinionOn, string locator)
    {
        var terms = SuccessiveCabinetTerms().Match(statement);
        if (!terms.Success)
            return null;

        var firstMandate = terms.Groups["firstMandate"].Value;
        var secondMandate = terms.Groups["secondMandate"].Value;
        var femaleMinister = terms.Groups["minister"].Value.StartsWith("Madame ", StringComparison.OrdinalIgnoreCase);
        var femalePronoun = terms.Groups["ministerPronoun"].Value.Equals("elle", StringComparison.OrdinalIgnoreCase);
        if (femalePronoun != femaleMinister || (terms.Groups["gender"].Length > 0) != femaleMinister
            || PortfolioContinuation().IsMatch(firstMandate) || PortfolioContinuation().IsMatch(secondMandate))
            return null;

        var role = terms.Groups["role"].Value;
        var first = ReadOffice($"{role}, alors {firstMandate} {terms.Groups["firstPeriod"].Value}",
            opinionOn, $"{locator}, proposition 1", out _);
        var second = ReadOffice($"{role}, alors {secondMandate} {terms.Groups["secondPeriod"].Value}",
            opinionOn, $"{locator}, proposition 2", out _);
        return first is { StartsOn.Precision: "day", EndsOn.Precision: "day" }
            && second is { StartsOn.Precision: "day", EndsOn.Precision: "day" }
            && first.EndsOn.Value < second.StartsOn.Value ? (first, second) : null;
    }

    private static HatvpPlannedMove? ReadPlannedMove(Match match, string locator)
    {
        if (!match.Success)
            return null;

        var company = match.Groups["company"].Value.Trim();
        var name = match.Groups["name"];
        var title = match.Groups["title"].Value.Trim();
        var scopedTitle = title + match.Groups["scope"].Value;
        var description = match.Groups["description"].Value;
        var type = match.Groups["type"];
        return AmbiguousCompany().IsMatch(company) || (name.Success && GenericOrganizationName().IsMatch(name.Value.Trim())) ||
            (match.Groups["associationDescription"].Success && type.Value != "Association") ||
            GenericPlannedTitle().IsMatch(title) ||
            MoveIntent().IsMatch($"{scopedTitle} {description}") || OtherMove().IsMatch($"{scopedTitle} {description}")
            ? null : new HatvpPlannedMove(scopedTitle, company + match.Groups["acronym"].Value, locator,
                type.Success ? type.Value.ToLowerInvariant() : null);
    }

    private static bool NumberMatches(Match heading, string catalogueNumber) =>
        // The catalogue includes the A designator for an Avis even when its published title omits it.
        heading.Groups["number"].Value == catalogueNumber ||
        (heading.Groups["kind"].Value == "Avis" && catalogueNumber.Contains("-A-", StringComparison.Ordinal) &&
         heading.Groups["number"].Value == catalogueNumber.Replace("-A-", "-", StringComparison.Ordinal));

    private static HatvpFormerOffice? ReadOffice(string sentence, DateOnly opinionOn, string locator, out string? datedOfficeRole)
    {
        datedOfficeRole = null;
        var reference = AttachedReferences().Match(sentence);
        if (reference.Success)
            sentence = sentence[..reference.Index].TrimEnd();

        HatvpOfficeDate? start = null;
        HatvpOfficeDate? end = null;
        var explicitlyOccupied = false;
        var hadCommaBeforePeriod = false;
        string? role = null;
        foreach (var pattern in DatedOfficePatterns)
        {
            var match = pattern.Match(sentence);
            if (!match.Success)
                continue;

            end = ReadDate(match.Groups["end"].Value);
            start = ReadDate(match.Groups["start"].Value, end?.Value.Year);
            if (start is null || end is null || start.Value > end.Value || LatestPossibleDate(end) > opinionOn)
                return null;
            role = match.Groups["role"].Value;
            explicitlyOccupied = match.Groups["occupation"].Success;
            hadCommaBeforePeriod = match.Groups["dateComma"].Success;
            break;
        }

        if (role is null && FormerWithoutDates().Match(sentence) is { Success: true } former)
            role = former.Groups["role"].Value;
        if (role is null || role.Length > 450 || OtherActivity().IsMatch(role))
            return null;

        if (explicitlyOccupied)
            datedOfficeRole = role;

        var cabinet = Cabinet().Match(role);
        var parliament = Parliamentary().Match(role);
        var administration = Administration().Match(role);
        if (!administration.Success && end is not null)
            administration = HighCommissioner().Match(role);
        var (organization, kind) = (cabinet.Success, parliament.Success, administration.Success) switch
        {
            (true, false, _) => (cabinet.Groups["organization"].Value, "ministerial_cabinet"),
            (false, true, false) => (parliament.Groups["organization"].Value, "parliamentary_collaboration"),
            (false, false, true) => (administration.Groups["organization"].Value, "administrative_assignment"),
            _ => (null, null)
        };
        return organization is null || kind is null ? null :
            new HatvpFormerOffice(role, organization, kind, locator, start, end,
                JorfReferences().Matches(reference.Value).Select(item => JorfUrl(item.Value)).Distinct().ToArray(), hadCommaBeforePeriod);
    }

    private static string JorfUrl(string id) => $"https://www.legifrance.gouv.fr/jorf/id/{id}";

    private static DateOnly LatestPossibleDate(HatvpOfficeDate date) => date.Precision switch
    {
        "year" => new DateOnly(date.Value.Year, 12, 31),
        "month" => new DateOnly(date.Value.Year, date.Value.Month, DateTime.DaysInMonth(date.Value.Year, date.Value.Month)),
        _ => date.Value
    };

    private static HatvpOfficeDate? ReadDate(string raw, int? sharedYear = null)
    {
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && raw.Length == 4)
            return new HatvpOfficeDate(new DateOnly(year, 1, 1), "year", raw);

        var value = raw.StartsWith("1er ", StringComparison.Ordinal) ? "1 " + raw[4..] : raw;
        if (sharedYear is { } tailYear && !EndsWithYear().IsMatch(value))
            value += $" {tailYear.ToString(CultureInfo.InvariantCulture)}";
        if (DateOnly.TryParseExact(value, "d MMMM yyyy", French, DateTimeStyles.None, out var day))
            return new HatvpOfficeDate(day, "day", raw);
        if (DateOnly.TryParseExact("1 " + value, "d MMMM yyyy", French, DateTimeStyles.None, out var month))
            return new HatvpOfficeDate(month, "month", raw);
        return null;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static Regex CaseInsensitive(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    [GeneratedRegex($@"\A(?:1 )?(?<kind>Avis|Délibération) n[°º] ?(?<number>{Year}-(?:[A-Z0-9]+-)?[0-9]{{1,6}}) du (?<date>{CalendarDate}) relati(?:f|ve) {HeadingPurpose} de (?<honorific>Madame|Monsieur) (?<given>{NamePart}) (?<family>{NamePart}) (?=(?:LE PR[ÉE]SIDENT(?: PAR INT[ÉE]RIM)? DE LA HAUTE AUTORIT[ÉE]|LA HAUTE AUTORIT[ÉE] POUR LA TRANSPARENCE))", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\bRend l'avis suivant\s*:\s*1\. (?<body>.+?) (?:(?<second>2\. )|I\. La saisine\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Introduction();

    [GeneratedRegex(@"\G[^.]{1,500}\.(?= I\. La saisine\b|(?: 1)?\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraph();

    [GeneratedRegex($@"\GDepuis (?<start>{Month} {Year}), (?<subject>(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart}){{0,3}})) " +
        $@"a rejoint, en qualité de {PlannedTitle}, (?:le|la) {PlannedOrganization}, {PlannedOrganizationType}" +
        $@"(?: spécialisée (?:dans|en) (?<sector>[^.;!?]{{1,220}}))?, après un avis de compatibilité(?: avec réserves?)? de la Haute Autorité en date du (?<prior>{FullDate})\.(?= |\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraphEmployment();

    [GeneratedRegex($@"\G(?: (?<subject>l'intéressé(?:e)?|(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart}){{0,3}})) " +
        @"souhaite désormais exercer les fonctions de [\p{L}\p{M}' &,–-]{2,170} au sein de la même société\.)?" +
        @"(?= I\. La saisine\b|(?: 1)?\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EmploymentContinuation();

    [GeneratedRegex(@"\b(?:mais|puis|sauf|sans|finalement|condition|renonc\w*|souhait\w*|envisag\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EmploymentQualification();

    [GeneratedRegex($@"\G(?:l'intéressé(?:e)?|(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart}){{0,3}})) (?:souhaite(?:rait)?|envisage(?:rait)?|projette(?:rait)?) (?:de |d')?(?:rejoindre|intégrer|occuper|exercer|devenir)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraphProjectOpening();

    [GeneratedRegex($@"\A(?<role>{HighCommissionerRole} (?:{Period}|{BetweenPeriod})), a saisi la Haute Autorité(?: pour la transparence de la vie publique)? d'une demande d'avis\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ApplicantApposition();

    [GeneratedRegex(@"\.(?= (?:[A-ZÀ-Ü]|l'intéress)) ", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SentenceBoundary();

    [GeneratedRegex($@"\A(?<subject>.+?) souhaite rejoindre (?:la {PlannedOrganizationType} {PlannedOrganization}|(?:la |l'(?=(?-i:Association) )){PlannedNamedOrganization})(?<acronym> \((?-i:[A-Z][A-Z0-9]{{1,11}})\))?(?:, (?<description>(?:spécialisée (?:dans|en)|dont l'objet social est|(?<associationDescription>association professionnelle qui)) {OrganizationNameCharacters}{{1,180}}), |,? )en qualité de {PlannedTitle}\.\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PlannedSentence();

    [GeneratedRegex($@"\Aa, {Period}, (?:exercé|occupé) {OfficeNoun} (?<role>[^,;.!?]+(?: {NamedCabinetAttribution}[^,;.!?]+(?:, [^,;.!?]+)*)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex IntroductoryOffice();

    [GeneratedRegex(NamedCabinetAttribution, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CabinetMinisterAttribution();

    [GeneratedRegex($@"\A relative à l'exercice des fonctions de {PlannedTitle} de la société,? {PlannedOrganization}, à l'état de projet\.\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RequestedMove();

    [GeneratedRegex(@"[«»""“”„‟]", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex QuotedSpeech();

    [GeneratedRegex(@"\b(?:ou|et|ainsi que|société|entreprise|monsieur|madame|titulaire|économie mixte|capitaux publics)\b|\A(?:X+|Anonyme|Non nommée)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AmbiguousCompany();

    [GeneratedRegex(@"\A(?:X+|Anonyme|Non nommée|nationale|régionale|locale|professionnelle|française)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GenericOrganizationName();

    [GeneratedRegex(@"\b(?:souhaite(?:nt|r|rait)?|envisage(?:nt|r|rait)?|projette(?:nt|r|rait)?|rejoindre)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MoveIntent();

    [GeneratedRegex(@"\b(?:ou|alternativement|à défaut|ainsi que|chez|auprès|au sein|pour le compte|monsieur|madame|société|entreprise)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OtherMove();

    [GeneratedRegex(@"\b(?:Monsieur|Madame|Mademoiselle|Mme|Mlle)\b|\bM\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NamedPerson();

    [GeneratedRegex(@"\A(?:(?:un |une |des )?(?:poste|emploi|activité|fonctions?|missions?)(?: (?:professionnel|professionnelle|salarié|salariée))?|salarié(?:e)?|cadre)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GenericPlannedTitle();

    [GeneratedRegex(@"\A(?:Précédemment|Parallèlement|Auparavant|Enfin),? ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Previous();

    [GeneratedRegex(@"\A(?:, *(?:(?:administrat(?:eur|rice) de l'(?:État|(?-i:[A-Z]{2,12})), )?qui )?|qui )", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex InitialApposition();

    [GeneratedRegex($@"\A{OfficeVerb} {OfficeNoun} (?<role>{CabinetTitle} (?:du|au) cabinet de (?<minister>{NamedMinister})), " +
        $@"(?<firstPeriod>{Period}), lorsqu'(?<ministerPronoun>elle|il) exerçait les fonctions de (?<firstMandate>ministre délégué(?<gender>e?) {Delegation}) " +
        $@"puis, (?<secondPeriod>{Period}), lorsqu'\k<ministerPronoun> exerçait celles de (?<secondMandate>ministre délégué\k<gender> {Delegation})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SuccessiveCabinetTerms();

    [GeneratedRegex(@"\b(?:avant|après|puis|lorsque|lorsqu'|depuis|jusqu'|ou|en qualité de|souhait\w*|envisag\w*|projet\w*|rejoin\w*|occup\w*|exerç\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PortfolioContinuation();

    [GeneratedRegex("(?:[,;] ?| )puis |; ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ConsecutiveOffice();

    [GeneratedRegex(@"\Aancien(?:ne)? (?<role>.+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FormerWithoutDates();

    [GeneratedRegex(@"\b(?:qui|lequel|laquelle|dont|envisag\w*|souhait\w*|pourrait|aurait|exercerait|occuperait|devrait|candidat\w*|société|entreprise|association|privé\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OtherActivity();

    [GeneratedRegex($@"\A{CabinetTitle} (?:(?:{CabinetQualifier} )?au sein du|de|du|au) (?<organization>cabinet (?:de (?:Monsieur|Madame) [^,;]+, alors {Minister}|(?:du|de la) {Minister}|ministériel))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Cabinet();

    [GeneratedRegex(@"\Acollaborat(?:eur|rice) parlementaire (?:au sein d[eu]|à|au) (?:l')?(?<organization>Assemblée nationale|Sénat)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Parliamentary();

    [GeneratedRegex($@"\A(?:chargé(?:e)? de mission|{Chief} de service|{Director}) (?:du|au|au sein du) (?<organization>ministère [^,;]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Administration();

    [GeneratedRegex($@"\A{HighCommissionerRole}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex HighCommissioner();

    [GeneratedRegex($@" \((?:JORF : )?{JorfId}(?:(?:,| et) {JorfId})*\)\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AttachedReferences();

    [GeneratedRegex(JorfId, RegexOptions.CultureInvariant, 1000)]
    private static partial Regex JorfReferences();

    [GeneratedRegex($@" {Year}\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EndsWithYear();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Whitespace();
}
