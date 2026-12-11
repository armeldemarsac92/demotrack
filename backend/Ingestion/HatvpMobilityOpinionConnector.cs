using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Demotrack.Canonical;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Ingestion;

internal sealed record HatvpMobilityOpinion(string Sha256, DateTimeOffset CollectedAt, HatvpMobilitySubject? Subject,
    bool IsAvailable = true);
internal sealed record HatvpMobilitySubject(string GivenName, string FamilyName, HatvpFormerOffice[] Offices,
    HatvpPlannedMove? PlannedMove = null, HatvpDocumentedEmployment? Employment = null, HatvpDocumentedBranch? Branch = null)
{
    public string[] PriorOpinionReferences { get; init; } = [];
}
internal sealed record HatvpFormerOffice(string Title, string Organization, string Kind, string Locator,
    HatvpOfficeDate? StartsOn, HatvpOfficeDate? EndsOn, string[] References, bool HadCommaBeforePeriod = false,
    HatvpFormerOffice? SupersededComposite = null);
internal sealed record HatvpOfficeDate(DateOnly Value, string Precision, string Raw);
internal sealed record HatvpPlannedMove(string Title, string Organization, string Locator, string? OrganizationType = null,
    string? OrganizationAcronym = null, string? FormerOrganizationLabel = null);
internal sealed record HatvpDocumentedEmployment(string Title, string Organization, string OrganizationType,
    HatvpOfficeDate? StartsOn, string Locator, string? OrganizationAcronym = null);
internal sealed record HatvpDocumentedBranch(string Name, string Acronym, string ParentName, string Locator);

internal sealed partial class HatvpMobilityOpinionConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "hatvp-mobility-opinions";
    private const int MaxPdfBytes = 4 * 1024 * 1024;
    private const int MaxPageCharacters = 40_000;
    private const string Month = "(?:janvier|février|mars|avril|mai|juin|juillet|août|septembre|octobre|novembre|décembre)";
    private const string Year = "[12][0-9]{3}";
    private const string CalendarDate = $@"(?:(?:[0-9]{{1,2}}(?:er)? )?{Month}(?: {Year})?|{Year})";
    private const string DayAndMonth = $@"(?:[0-9]{{1,2}}|1er) {Month}";
    private const string FullDate = $@"{DayAndMonth} {Year}";
    private const string Period = $@"(?:du|de) (?<start>{CalendarDate}) (?:au|à) (?<end>{CalendarDate})(?![\p{{L}}0-9])";
    private const string BetweenPeriod = $@"entre le (?<start>{FullDate}) et le (?<end>{FullDate})";
    private const string HeadingPurpose = @"(?:(?:à la|au projet de) (?:mobilité|reconversion) professionnelle)";
    private const string IntroductionOpening = @"\bRend\s+l['’]avis\s+suivant\s*:\s*1\.\s+";
    private const string NamePart = @"\p{Lu}[\p{Ll}\p{M}]+(?:[-']\p{Lu}?[\p{Ll}\p{M}]+)*";
    private const string ApplicantFamilyName = $@"(?:de la |de |du |des |d'|\p{{Lu}}')?{NamePart}";
    private const string OfficeVerb = "(?:a (?:exercé|occupé)|exerçait|occupait)";
    private const string OfficeNoun = "(?:les fonctions|le poste|l'emploi) de";
    private const string Director = @"direct(?:eur|rice)(?:(?:-| )(?:adjoint(?:e)?|général(?:e)?))?";
    private const string Chief = @"chef(?:fe)?(?: adjoint(?:e)?)?";
    private const string CabinetTitle = $@"(?:conseill(?:er|ère)(?: spécia(?:l|le)| technique| politique| diplomatique| parlementaire)?|{Director}|{Chief}|chargé(?:e)? de mission|collaborat(?:eur|rice)|membre)";
    private const string Minister = @"(?:Premier ministre|ministre|secrétaire d'État)(?:(?: |, )[^;]+)?";
    private const string NamedMinister = $@"(?:Monsieur|Madame) (?-i:{NamePart}(?: (?:de |du |des |d')?{NamePart}){{0,3}})";
    private const string NamedCabinetAttribution = $@"\bcabinet de {NamedMinister}, alors (?=Premier ministre\b|ministre\b|secrétaire d'État\b)";
    private const string PortfolioWord = @"(?-i:[\p{Ll}\p{M}]+(?:[-'][\p{Ll}\p{M}]+)*)";
    private const string PortfolioPreposition = @"(?:de l'|de (?:la )?|du |des |d'|aux? )";
    private const string PortfolioPart = $@"{PortfolioPreposition}{PortfolioWord}(?: {PortfolioWord}){{0,6}}";
    private const string Portfolio = $@"{PortfolioPart}(?:(?:,| et) {PortfolioPart}){{0,6}}";
    private const string Delegation = $@"auprès (?:du|de la) ministre {Portfolio}, chargé\k<gender> {Portfolio}";
    private const string CabinetReferralWord = $@"(?:{PortfolioWord}|(?-i:Parlement))";
    private const string ReferringPortfolioPart = $@"(?:de l'|de (?:la )?|du |des |d'|aux? )(?:{CabinetReferralWord}|(?-i:{NamePart}))(?: {CabinetReferralWord}){{0,10}}";
    private const string ReferringPortfolio = $@"{ReferringPortfolioPart}(?:(?:,| et) {ReferringPortfolioPart}){{0,6}}";
    private const string ReferringMinistry = $@"(?:du|de la) ministre (?<portfolio>{ReferringPortfolio})";
    private const string ExactCabinetPeriod = $@"du {FullDate} au {FullDate}";
    private const string ReferringCabinetPeriod = $@"du {DayAndMonth}(?: {Year})? au {FullDate}";
    // Bare coordinated terms must identify duties for a single adviser position.
    private const string AdviserDuty = @"(?:affaires publiques|communication|culture|discours|élus|parlementaire|presse|protocole|relations institutionnelles|territoires)";
    private const string AppointmentAdviserDuty = $@"(?:{AdviserDuty}|orientation|enseignement professionnel|apprentissage)";
    private const string ReferralRequest = "a saisi la Haute Autorité(?: pour la transparence de la vie publique)? d'une demande d'avis ";
    private const string CabinetQualifier = @"(?:(?!\b(?:Monsieur|Madame|assisté|accompagné)\b)[^;])+?";
    private const string CommissionerSector = @"(?:(?!\b(?:Monsieur|Madame|assisté(?:e)?|accompagné(?:e)?)\b)[^,;.!?])+";
    private const string HighCommissionerRole = $@"haut(?:e)?-commissaire (?:(?:au|aux|à) |en charge de |chargé(?:e)? (?:de|du|des) ){CommissionerSector}, délégué(?:e)? auprès (?:du|de la) (?<organization>ministre (?:(?:de|du|des|aux) |d'|chargé(?:e)? (?:de|du|des) ){CommissionerSector})";
    private const string OrganizationNameCharacters = @"[\p{L}\p{M}\p{Nd}' &-]";
    private const string OrganizationName = $@"(?-i:\p{{Lu}}){OrganizationNameCharacters}{{1,119}}";
    private const string PlannedOrganization = $@"(?<company>{OrganizationName})";
    private const string PlannedOrganizationType = @"(?:(?<type>société anonyme)(?: \(SA\))?|(?<type>société par actions simplifiée)" +
        @"(?: unipersonnelle(?: \(SASU\))?| \(SAS\))?|(?<type>société)(?! (?:anonyme|par actions)\b))";
    private const string GieType = @"(?<type>groupement d'intérêt économique)(?: \((?-i:GIE)\))?";
    private const string PlannedCollectiveType = $@"(?<collective>(?<type>syndicat professionnel)|{GieType})";
    private const string Acronym = @"(?-i:[A-Z][A-Z0-9]{1,11})";
    private const string NamedOrInterestedSubject = $@"(?<subject>l'intéressé(?:e)?|{NamedMinister})";
    private const string EndOfSecondParagraph = @"(?= I\. La saisine\b|(?: 1)?\z)";
    private const string PlannedNamedOrganization = $@"(?<company>(?<type>(?-i:Fédération|Association)) (?<name>\p{{L}}{OrganizationNameCharacters}{{0,106}}[\p{{L}}\p{{M}}\p{{Nd}}]))";
    private const string PlannedTitle = @"(?<title>\p{L}[\p{L}\p{M}\p{Nd}' &-]{1,149})(?<scope> \(périmètre \p{L}[\p{L}\p{M}' -]{0,40}\))?";
    private const string ProjectTiming = @"(?:(?<projectTiming>désormais|à présent) )?";
    private const string RetrospectiveActivity = @"en qualité de [^,;.!?]{1,250}(?: ?!)?";
    private const string SecondParagraphIntent = $@"(?<subject>l'intéressé(?:e)?|(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart}){{0,3}})) (?:souhaite(?:rait)?|envisage(?:rait)?|projette(?:rait)?)";
    private const string DirectorPortfolioPart = $@"{PortfolioPreposition}(?!et\b){PortfolioWord}(?: (?!et\b){PortfolioWord}){{0,6}}";
    private const string CoordinatedDirectorTitle = $@"(?<title>(?<coordinatedTitle>{Director} {DirectorPortfolioPart}(?:, {DirectorPortfolioPart}){{1,5}}(?: et {DirectorPortfolioPart})?))";
    private const string CompanySector = $@"{PortfolioWord}(?: {PortfolioWord}){{0,20}}";
    private const string CompanySectorList = $@"{CompanySector}(?:, (?!ainsi que ){CompanySector}){{0,4}}, (?<sectorLink>ainsi que )(?=l'|(?:le|la|les|un|une|des) ){CompanySector}";
    private const string ParliamentaryRole = @"collaborat(?:eur|rice) (?:de groupe )?parlementaire " +
        @"(?:au sein d[eu]|à|au) (?:l')?(?<organization>Assemblée nationale|Sénat)";
    private const string JorfId = @"JORF(?:ARTI|TEXT)[0-9]{12}";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly Regex[] DatedOfficePatterns =
    [
        CaseInsensitive($@"\A(?<occupation>exerçait précédemment), du (?<start>{FullDate}) au (?<end>{FullDate}), des fonctions de (?<role>{ParliamentaryRole})\z"),
        CaseInsensitive($@"\A(?<occupation>{OfficeVerb}),? {Period},? {OfficeNoun} (?<role>.+)\z"),
        CaseInsensitive($@"\A{Period},? (?<occupation>{OfficeVerb}) {OfficeNoun} (?<role>.+)\z"),
        IntroductoryOffice(),
        CaseInsensitive($@"\A(?:(?:{OfficeVerb} {OfficeNoun}|a été) )?(?<role>.+?)(?<dateComma>,)? (?:{Period}|{BetweenPeriod})\z")
    ];

    public static bool IsOfficialPdf(Uri url) =>
        url is { Scheme: "https", IsDefaultPort: true, Host: "www.hatvp.fr", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0 } &&
        url.AbsolutePath.StartsWith("/wordpress/wp-content/uploads/", StringComparison.Ordinal) &&
        url.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public Task<HatvpMobilityOpinion> ReadAsync(Uri url, string number, DateOnly opinionOn, CancellationToken token) =>
        ReadPdfAsync(url, (document, sha256, collectedAt, readToken) => new HatvpMobilityOpinion(sha256, collectedAt,
            document is null ? null : Extract(ReadPage(document, 1, readToken), number, opinionOn,
                index => index <= document.NumberOfPages ? ReadPage(document, index, readToken) : null),
            IsAvailable: document is not null), token);

    public Task<(MobilityDocumentReadingDocument? Document, HatvpMobilityOpinion? Unavailable)> ReadDocumentAsync(
        EthicsOpinionObservation opinion, CancellationToken token) => ReadPdfAsync<(MobilityDocumentReadingDocument?, HatvpMobilityOpinion?)>(
            new Uri(opinion.ReferenceUrl), (document, sha256, collectedAt, readToken) => document is null
                ? ((MobilityDocumentReadingDocument?)null, new HatvpMobilityOpinion(sha256, collectedAt, null, IsAvailable: false))
                : (new MobilityDocumentReadingDocument(opinion, sha256,
                    Enumerable.Range(1, document.NumberOfPages).Select(index => ReadPage(document, index, readToken)).ToArray(), collectedAt),
                    (HatvpMobilityOpinion?)null), token);

    private async Task<T> ReadPdfAsync<T>(Uri url, Func<PdfDocument?, string, DateTimeOffset, CancellationToken, T> read,
        CancellationToken token)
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
            return read(null, Hash(Encoding.UTF8.GetBytes($"{url}:unavailable")), collectedAt, timeout.Token);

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

            var result = read(pdf, Hash(payload), collectedAt, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException or RegexMatchTimeoutException)
        {
            throw new InvalidDataException("Le PDF de l’avis HATVP ne permet pas une lecture documentaire fiable.", error);
        }
    }

    private static string ReadPage(PdfDocument document, int index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ContentOrderTextExtractor.GetText(document.GetPage(index), true);
    }

    internal static HatvpMobilitySubject? Extract(string page, string number, DateOnly opinionOn, Func<int, string?>? readEvidencePage = null)
    {
        if (page.Length > MaxPageCharacters)
            throw new InvalidDataException("Le texte de la première page de l’avis HATVP dépasse les limites de lecture.");

        var text = NormalizePage(page);
        var heading = Heading().Match(text);
        if (!heading.Success || !NumberMatches(heading, number) || ReadDate(heading.Groups["date"].Value) is not { } date ||
            date.Precision != "day" || date.Value != opinionOn)
            return null;

        var family = heading.Groups["family"].Value;
        var honorificText = heading.Groups["honorific"].Value;
        var honorific = Regex.Escape(honorificText);
        var introductionStart = heading.Index + heading.Length;
        var introduction = Introduction().Match(text, introductionStart);
        var given = heading.Groups["given"].Value;
        if (given.Length == 0)
        {
            if (!introduction.Success ||
                ReadApplicantGivenName(introduction.Groups["body"].Value, honorific, family) is not { } explicitGiven)
                return null;

            given = explicitGiven;
        }

        var namedApplicant = $@"{honorific} (?:{Regex.Escape(given)} )?{Regex.Escape(family)}";
        var exactApplicant = CaseInsensitive($@"\A{namedApplicant}\z");
        var fullApplicant = CaseInsensitive($@"\A{honorific} {Regex.Escape(given)} {Regex.Escape(family)}\z");
        var secondPage = new Lazy<string?>(() => readEvidencePage?.Invoke(2));
        var usesNextPageBoundary = !introduction.Success;
        var introductionText = introduction.Groups["body"].Value;
        var preamble = usesNextPageBoundary ? "" : text[introductionStart..introduction.Index];
        string? paginatedSecondParagraph = null;
        if (usesNextPageBoundary)
        {
            var paginated = PaginatedIntroduction().Match(page);
            if (!paginated.Success || ReadPaginatedSecondParagraph(secondPage.Value, exactApplicant) is not { } paragraph)
                return null;

            introductionText = NormalizePage(paginated.Groups["body"].Value);
            paginatedSecondParagraph = paragraph;
            preamble = NormalizePage(page[..paginated.Index]);
        }
        var priorOpinionReferences = ReadPriorOpinionReferences(preamble, fullApplicant, number, opinionOn);

        var applicant = $"{honorificText} {given} {family}, ";
        if (introductionText.StartsWith(applicant, StringComparison.Ordinal) &&
            ApplicantApposition().Match(introductionText[applicant.Length..]) is { Success: true } applicantOffice &&
            ReadOffice(applicantOffice.Groups["role"].Value, opinionOn, "Page 1, paragraphe 1, phrase 1", out _) is { } publicOffice)
        {
            var plannedMove = usesNextPageBoundary ? null : ReadPlannedMove(
                RequestedMove().Match(introductionText[(applicant.Length + applicantOffice.Length)..]), "Page 1, paragraphe 1, phrase 1");
            return new HatvpMobilitySubject(given, family, [publicOffice], plannedMove)
            {
                PriorOpinionReferences = priorOpinionReferences
            };
        }

        var namedSubject = CaseInsensitive($@"\b(?:sur |à )la mobilité professionnelle de {honorific} {Regex.Escape(given)} {Regex.Escape(family)}(?=,|\s|$)");
        var named = namedSubject.Matches(introductionText);
        if (named.Count != 1)
            return null;

        var roles = introductionText[(named[0].Index + named[0].Length)..];
        var interestedParty = honorificText == "Madame" ? "l'intéressée" : "l'intéressé";
        var subject = $@"(?:{interestedParty}|{namedApplicant})";
        var explicitSubject = CaseInsensitive($@"\A(?:(?<period>{Period}),? )?(?<subject>{subject}) ");
        var continuedSubject = CaseInsensitive($@"\A(?<period>{Period}), {(honorificText == "Madame" ? "elle" : "il")} ");
        var offices = new List<HatvpFormerOffice>();
        var sentences = SentenceBoundary().Split(roles);
        var quotedIntroduction = QuotedSpeech().IsMatch(introductionText);
        var referral = introductionText[..named[0].Index];
        var confirmedAdviser = readEvidencePage is not null && !quotedIntroduction &&
            introduction.Groups["saisine"].Success &&
            ReferralLegalBasis().Match(text, introduction.Index + introduction.Length) is { Success: true } legalBasis &&
            !NamedPerson().IsMatch(legalBasis.Value) && !CabinetMention().IsMatch(legalBasis.Value) &&
            MinisterialReferral().IsMatch(referral)
                ? ReadConfirmedAdviser(sentences, interestedParty, family, exactApplicant, opinionOn, secondPage, readEvidencePage)
                : null;
        int? lastApplicantOfficeSentence = null;
        int? lastEllipticCabinetSentence = null;
        var applicantRemainsSubject = true;
        var applicantBeforeLastSentence = false;
        for (var index = 0; index < sentences.Length; index++)
        {
            if (index == sentences.Length - 1)
                applicantBeforeLastSentence = applicantRemainsSubject;

            if (index == 1 && confirmedAdviser is not null)
            {
                offices.Add(confirmedAdviser);
                lastApplicantOfficeSentence = index;
                applicantRemainsSubject = true;
                continue;
            }

            var sentence = sentences[index].Trim(' ', '.');
            var sentenceLocator = $"Page 1, paragraphe 1, phrase {index + 1}";
            if (index == 1 && !quotedIntroduction && SuccessiveCabinetIntroduction().IsMatch(sentences[0]) &&
                MinisterialReferral().IsMatch(referral) && sentence.StartsWith(interestedParty + " ", StringComparison.OrdinalIgnoreCase) &&
                ReadSuccessiveCabinetAppointments(sentence[(interestedParty.Length + 1)..], opinionOn, sentenceLocator) is { } appointments)
            {
                offices.Add(appointments.First);
                offices.Add(appointments.Second);
                lastApplicantOfficeSentence = index;
                applicantRemainsSubject = true;
                continue;
            }

            if (index > 0 && !quotedIntroduction && applicantRemainsSubject && lastApplicantOfficeSentence == index - 1 &&
                offices is [.., var precedingOffice] && CanContinueApplicantFrom(precedingOffice) &&
                continuedSubject.Match(sentence) is { Success: true } continued &&
                !NamesCompetingPerson(introductionText, honorific, given, family))
            {
                var subjectLocator = $"Page 1, paragraphe 1, phrase {index}";
                var period = continued.Groups["period"].Value;
                var statement = sentence[continued.Length..];
                if (precedingOffice.Kind == "ministerial_cabinet" && ReadSuccessiveCabinetChiefs($"{period}, {statement}",
                    opinionOn, sentenceLocator, introductionText, offices, preserveComposite: false) is { } continuedOffices)
                {
                    offices.Add(continuedOffices.First with { Locator = $"{continuedOffices.First.Locator} ; {subjectLocator}" });
                    offices.Add(continuedOffices.Second with { Locator = $"{continuedOffices.Second.Locator} ; {subjectLocator}" });
                    lastApplicantOfficeSentence = index;
                    continue;
                }

                if (ReadContinuedCabinetAssignment(period, statement, precedingOffice, opinionOn,
                    $"{sentenceLocator} ; {subjectLocator}") is { } continuedOffice)
                {
                    offices.Add(continuedOffice);
                    lastApplicantOfficeSentence = index;
                    continue;
                }
            }

            var clauses = ConsecutiveOffice().Split(sentence);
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

                var locator = sentenceLocator;
                if (clauses.Length == 1 &&
                    (ReadSuccessiveCabinetOffices(statement, opinionOn, locator) ??
                        (quotedIntroduction ? null : ReadSuccessiveCabinetChiefs(
                            statement, opinionOn, locator, introductionText, offices))) is { } cabinetOffices)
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
                if (index == 0 && clauses.Length == 1)
                {
                    office ??= ReadReferringCabinet(referral, clauses[0].Trim(), opinionOn, locator);
                    if (!quotedIntroduction)
                        office ??= ReadRegionalDirector(referral, clauses[0].Trim(), opinionOn, locator);
                }
                if (office is not null)
                {
                    offices.Add(office);
                    if (clause == 0 && clauses.Length == 2 && ContinuesCabinetOffice(office, sentence, opinionOn))
                        lastEllipticCabinetSentence = index;
                }

                var previousCabinet = clauses.Length == 1 && namedParty.Success &&
                    ((datedOfficeRole is not null && EarlierCabinetPortfolio().IsMatch(datedOfficeRole)) ||
                     (index == sentences.Length - 2 && !quotedIntroduction && applicantRemainsSubject &&
                      lastApplicantOfficeSentence == index - 1 && exactApplicant.IsMatch(namedParty.Groups["subject"].Value) &&
                      ContinuesEarlierNamedCabinetSubject(statement, offices[^1], opinionOn) &&
                      !NominalProject().IsMatch(introductionText[..^sentences[^1].Length]) &&
                      !NamesCompetingPerson(introductionText, honorific, given, family)));
                if ((clauses.Length == 1 && office is not null) || (clause == 0 && index == sentences.Length - 2 &&
                    (previousCabinet || NamesApplicantInEarlierOffice(sentences[index], namedApplicant))))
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
        var project = Match.Empty;
        var employment = !quotedIntroduction && introduction.Groups["saisine"].Success && ReferringCabinetAuthority().IsMatch(referral) &&
            sentences.Length == 2 && lastApplicantOfficeSentence == 0 && offices.Count == 1 &&
            offices[0].StartsOn is { Precision: "day" } && offices[0].EndsOn is { Precision: "day" } &&
            !NamesCompetingPerson(introductionText, honorific, given, family)
                ? ReadStartedEmployment(sentences[1].Trim(), interestedParty, fullApplicant, opinionOn)
                : null;
        if (!quotedIntroduction && paginatedSecondParagraph is not null &&
            !MoveIntent().IsMatch(introductionText) && !NominalProject().IsMatch(introductionText))
        {
            var planned = MatchPlannedSentence(paginatedSecondParagraph, allowRoleBeforeCompany: true);
            if (!planned.Success && PlannedSingleMemberCompanyProject().Match(paginatedSecondParagraph) is { Success: true } subsidiary &&
                IsUnqualifiedSingleMemberCompanyProject(subsidiary))
                planned = subsidiary;

            var plannedSubject = planned.Groups["subject"].Value;
            if ((fullApplicant.IsMatch(plannedSubject) ||
                 (exactApplicant.IsMatch(plannedSubject) && !NamesCompetingPerson(introductionText, honorific, given, family))) &&
                !SequentialProjectTitles().IsMatch(planned.Groups["title"].Value))
                move = ReadPlannedMove(planned, "Page 2, paragraphe 2, phrase 1");
        }
        else if (!quotedIntroduction && !usesNextPageBoundary)
        {
            var hasSecondParagraph = introduction.Groups["second"].Success;
            var secondStart = introduction.Index + introduction.Length;
            if (hasSecondParagraph && !MoveIntent().IsMatch(introductionText) && !NominalProject().IsMatch(introductionText) &&
                CurrentGieEmployment().Match(text, secondStart) is { Success: true } currentEmployment)
            {
                var name = currentEmployment.Groups["subject"].Value;
                var hasContinuity = applicantRemainsSubject && lastApplicantOfficeSentence == sentences.Length - 1 &&
                    !NamesCompetingPerson(introductionText, honorific, given, family);
                var future = GieEmploymentProject().Match(text, secondStart + currentEmployment.Length);
                if (future.Success && (fullApplicant.IsMatch(name) ||
                    (hasContinuity && (exactApplicant.IsMatch(name) || name.Equals(interestedParty, StringComparison.OrdinalIgnoreCase)))))
                {
                    employment = ReadCurrentGieEmployment(currentEmployment, preamble, fullApplicant, number, opinionOn);
                    if (employment is not null)
                    {
                        var futureSubject = future.Groups["subject"].Value;
                        if ((exactApplicant.IsMatch(futureSubject) || futureSubject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase)) &&
                            ReadPlannedMove(future, "Page 1, paragraphe 2, phrase 3") is { } nextRole &&
                            nextRole.Organization.Equals(employment.Organization, StringComparison.OrdinalIgnoreCase) &&
                            !nextRole.Title.Equals(employment.Title, StringComparison.OrdinalIgnoreCase))
                        {
                            move = nextRole with { OrganizationType = employment.OrganizationType, OrganizationAcronym = employment.OrganizationAcronym };
                        }
                        return new HatvpMobilitySubject(given, family, offices.ToArray(), move, employment)
                        {
                            PriorOpinionReferences = priorOpinionReferences
                        };
                    }
                }
            }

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
            var secondProject = MatchPlannedSentence(secondParagraph, allowRoleBeforeCompany: true);
            var secondSubject = secondProject.Groups["subject"].Value;
            var namesApplicant = exactApplicant.IsMatch(secondSubject);
            if (namesApplicant || secondSubject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase))
            {
                var anchored = applicantRemainsSubject && (namesApplicant || lastApplicantOfficeSentence == sentences.Length - 1);
                var describedCompany = IsDescribedCompanyProject(secondProject);
                if (describedCompany)
                    anchored = (anchored || (!namesApplicant &&
                        ContinuesDatedNamedCabinetSubject(sentences[^1], explicitSubject, exactApplicant, offices[^1], opinionOn))) &&
                        !NamesCompetingPerson(introductionText, honorific, given, family);
                if (!anchored && namesApplicant && secondProject.Groups["projectTiming"].Success &&
                    RetrospectiveCareer().Match(sentences[^1].Trim(' ', '.')) is { Success: true } career &&
                    exactApplicant.IsMatch(career.Groups["subject"].Value) && !NamedPerson().IsMatch(career.Groups["activities"].Value) &&
                    !NamesCompetingPerson(introductionText, honorific, given, family) && !NominalProject().IsMatch(introductionText))
                    anchored = true;
                if (!MoveIntent().IsMatch(introductionText) &&
                    (!(describedCompany || secondProject.Groups["collective"].Success) || !NominalProject().IsMatch(introductionText)) &&
                    (fullApplicant.IsMatch(secondSubject) || anchored))
                {
                    project = secondProject;
                    move = ReadPlannedMove(secondProject, "Page 1, paragraphe 2, phrase 1");
                }
            }
            else if (!(hasSecondParagraph && SecondParagraphIntentOpening().IsMatch(text, secondStart)) &&
                !MoveIntent().IsMatch(string.Join(' ', sentences[..^1])))
            {
                var planned = MatchPlannedSentence(sentences[^1].Trim(), allowRoleBeforeCompany: true);
                var plannedSubject = planned.Groups["subject"].Value;
                var continuesCollective = planned.Groups["collective"].Success &&
                    lastEllipticCabinetSentence == sentences.Length - 2 &&
                    !NamesCompetingPerson(introductionText, honorific, given, family);
                var anchored = (applicantBeforeLastSentence && exactApplicant.IsMatch(plannedSubject)) ||
                    (plannedSubject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase) &&
                     (lastApplicantOfficeSentence == sentences.Length - 2 || continuesCollective));
                var describedCompany = IsDescribedCompanyProject(planned);
                if (describedCompany)
                    anchored = anchored && !NamesCompetingPerson(introductionText, honorific, given, family);
                if ((fullApplicant.IsMatch(plannedSubject) || anchored) &&
                    (!describedCompany || !NominalProject().IsMatch(introductionText[..^sentences[^1].Length])) &&
                    (!planned.Groups["collective"].Success || !NominalProject().IsMatch(introductionText)))
                {
                    project = planned;
                    move = ReadPlannedMove(planned, $"Page 1, paragraphe 1, phrase {sentences.Length}");
                }
            }
        }
        var branch = move is null ? null : ReadDocumentedBranch(project, move, text, secondPage);
        return new HatvpMobilitySubject(given, family, offices.ToArray(), move, employment, branch)
        {
            PriorOpinionReferences = priorOpinionReferences
        };
    }

    private static string? ReadPaginatedSecondParagraph(string? page, Regex applicant)
    {
        if (page is not { Length: <= MaxPageCharacters })
            return null;

        var text = NormalizePage(PageTwoNumberLine().Replace(page, "", count: 1));
        const string marker = "2. ";
        return text.StartsWith(marker, StringComparison.Ordinal) &&
            SecondParagraphProjectOpening().Match(text, marker.Length) is { Success: true } opening &&
            applicant.IsMatch(opening.Groups["subject"].Value) ? SecondParagraph().Match(text, marker.Length).Value : null;
    }

    private static bool NamesCompetingPerson(string introduction, string honorific, string given, string family)
    {
        var surname = $@"{Regex.Escape(family)}(?![\p{{L}}\p{{M}}'-])";
        var honorifics = honorific.Equals("Madame", StringComparison.OrdinalIgnoreCase)
            ? $@"(?:{honorific}|Mme\.?|Mlle\.?|Mademoiselle)" : $@"(?:{honorific}|M\.)";
        return CaseInsensitive($@"\b{honorifics} (?!{Regex.Escape(given)} {surname})(?-i:{NamePart}(?: {NamePart}){{0,2}}) {surname}")
            .IsMatch(introduction);
    }

    private static string? ReadApplicantGivenName(string introduction, string honorific, string family)
    {
        var referrals = CaseInsensitive($@"\b(?:sur |à )la mobilité professionnelle de {honorific} " +
            $@"(?<given>(?-i:{NamePart})) {Regex.Escape(family)}(?=,|\s|$)").Matches(introduction);
        if (referrals.Count != 1 || QuotedSpeech().IsMatch(introduction))
            return null;

        var referral = introduction[..referrals[0].Index];
        if (!ReferringCabinetAuthority().IsMatch(referral) && !RegionalCouncilReferral().IsMatch(referral))
            return null;

        var given = referrals[0].Groups["given"].Value;
        return NamesCompetingPerson(introduction, honorific, given, family) ? null : given;
    }

    private static bool ContinuesDatedNamedCabinetSubject(string sentence, Regex explicitSubject, Regex applicant,
        HatvpFormerOffice precedingOffice, DateOnly opinionOn)
    {
        var statement = sentence.Trim(' ', '.');
        var named = explicitSubject.Match(statement);
        if (!named.Success || !applicant.IsMatch(named.Groups["subject"].Value) ||
            SameNamedCabinetFunctions().Match(statement, named.Length) is not { Success: true } office)
            return false;

        var end = ReadDate(named.Groups["end"].Value);
        var start = ReadDate(named.Groups["start"].Value);
        var mandate = office.Groups["mandate"].Value;
        return precedingOffice.EndsOn is { Precision: "day" } precedingEnd &&
            start is { Precision: "day" } && end is { Precision: "day" } &&
            precedingEnd.Value < start.Value && start.Value <= end.Value && end.Value <= opinionOn &&
            !NamedPerson().IsMatch(mandate) && !OtherActivity().IsMatch(mandate) && !PortfolioContinuation().IsMatch(mandate);
    }

    private static bool ContinuesCabinetOffice(HatvpFormerOffice office, string sentence, DateOnly opinionOn)
    {
        if (office is not { Kind: "ministerial_cabinet", EndsOn.Precision: "day" } ||
            EllipticCabinetContinuation().Match(sentence) is not { Success: true } continuation)
            return false;

        var mandate = continuation.Groups["mandate"].Value;
        var end = ReadDate(continuation.Groups["end"].Value);
        var start = ReadDate(continuation.Groups["start"].Value, end?.Value.Year);
        return start is { Precision: "day" } && end is { Precision: "day" } &&
            office.EndsOn.Value < start.Value && start.Value <= end.Value && end.Value <= opinionOn &&
            !NamedPerson().IsMatch(mandate) && !OtherActivity().IsMatch(mandate) && !PortfolioContinuation().IsMatch(mandate);
    }

    private static bool ContinuesEarlierNamedCabinetSubject(string statement, HatvpFormerOffice precedingOffice, DateOnly opinionOn)
    {
        if (precedingOffice is not { Kind: "ministerial_cabinet", StartsOn: { Precision: "day" } precedingStart } ||
            EarlierNamedCabinetFunction().Match(statement) is not { Success: true } earlier)
            return false;

        var mandate = earlier.Groups["mandate"].Value;
        var femaleMinister = earlier.Groups["minister"].Value.StartsWith("Madame ", StringComparison.OrdinalIgnoreCase);
        var femalePronoun = earlier.Groups["ministerPronoun"].Value.Equals("elle", StringComparison.OrdinalIgnoreCase);
        return femaleMinister == femalePronoun && femaleMinister == (earlier.Groups["gender"].Length == 1) &&
            ReadDate(earlier.Groups["start"].Value) is { } start && ReadDate(earlier.Groups["end"].Value) is { } end &&
            start.Value <= end.Value && end.Value < precedingStart.Value && end.Value <= opinionOn &&
            !OtherActivity().IsMatch(mandate) && !PortfolioContinuation().IsMatch(mandate);
    }

    private static HatvpFormerOffice? ReadConfirmedAdviser(string[] sentences, string interestedParty, string family,
        Regex applicant, DateOnly opinionOn, Lazy<string?> secondPage, Func<int, string?> readEvidencePage)
    {
        if (sentences.Length is < 2 or > 3 ||
            CurrentPublicAssignment().Match(sentences[0]) is not { Success: true } current ||
            ReadDate(current.Groups["date"].Value) is not { Precision: "day" } currentFrom || currentFrom.Value > opinionOn)
            return null;

        var currentRole = current.Groups["role"].Value;
        if (CabinetMention().IsMatch(currentRole) || OtherActivity().IsMatch(currentRole) || PortfolioContinuation().IsMatch(currentRole))
            return null;

        if (sentences.Length == 3)
        {
            var project = MatchPlannedSentence(sentences[2]);
            if (!applicant.IsMatch(project.Groups["subject"].Value) ||
                CabinetMention().IsMatch(project.Value) || ReadPlannedMove(project, "Page 1, paragraphe 1, phrase 3") is null)
                return null;
        }

        var advisory = NamedAdvisoryOffice().Match(sentences[1].TrimEnd(' ', '.'));
        var subject = advisory.Groups["subject"].Value;
        if (!advisory.Success || (!applicant.IsMatch(subject) && !subject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase)) ||
            ReadDate(advisory.Groups["start"].Value) is not { Precision: "day" } start ||
            ReadDate(advisory.Groups["end"].Value) is not { Precision: "day" } end ||
            start.Value > end.Value || end.Value >= currentFrom.Value || end.Value < opinionOn.AddYears(-3))
            return null;

        var title = advisory.Groups["title"].Value;
        var minister = advisory.Groups["minister"].Value;
        var portfolio = advisory.Groups["portfolio"].Value;
        if (MultipleOfficeTitles().IsMatch(title) || OtherActivity().IsMatch(title) || OtherActivity().IsMatch(portfolio) ||
            PortfolioContinuation().IsMatch(title) || PortfolioContinuation().IsMatch(portfolio) ||
            minister.EndsWith(" " + family, StringComparison.OrdinalIgnoreCase))
            return null;

        if (secondPage.Value is not { Length: <= MaxPageCharacters } secondPageText)
            return null;

        var text = NormalizePage(secondPageText);
        var nextSection = ReferralSectionEnd().Match(text);
        if (!nextSection.Success || nextSection.Index == 0)
            return null;

        var saisine = text[..nextSection.Index];
        var confirmations = CabinetConfirmationParagraph().Matches(saisine);
        if (QuotedSpeech().IsMatch(saisine) || confirmations.Count != 1 ||
            !applicant.IsMatch(confirmations[0].Groups["subject"].Value))
            return null;

        var confirmation = confirmations[0];
        var otherText = text.Remove(confirmation.Index, confirmation.Length);
        if (NamedPerson().IsMatch(otherText) || CabinetMention().IsMatch(StatutoryCabinetEmployment().Replace(otherText, "", count: 1)))
            return null;

        if (readEvidencePage(3) is not { Length: <= MaxPageCharacters } thirdPage)
            return null;

        var thirdText = NormalizePage(thirdPage);
        var restrictions = CabinetColleagueRestriction().Matches(thirdText);
        if (QuotedSpeech().IsMatch(thirdText) || restrictions.Count != 1)
            return null;

        var restriction = restrictions[0];
        var restrictedApplicant = restriction.Groups["subject"].Value;
        var otherThirdPageText = thirdText.Remove(restriction.Index, restriction.Length);
        var sameApplicant = CaseInsensitive($@"\b{Regex.Escape(restrictedApplicant)}(?=\z|[ .,:;!?])");
        if (!applicant.IsMatch(restrictedApplicant) ||
            !minister.Equals(restriction.Groups["minister"].Value, StringComparison.OrdinalIgnoreCase) ||
            CabinetMention().IsMatch(otherThirdPageText) ||
            NamedPerson().IsMatch(sameApplicant.Replace(otherThirdPageText, "")))
            return null;

        var paragraph = confirmation.Groups["paragraph"].Value;
        var restrictionParagraph = restriction.Groups["paragraph"].Value;
        return new HatvpFormerOffice(title, $"cabinet de {minister}, alors {portfolio}", "ministerial_cabinet",
            $"Page 1, paragraphe 1, phrase 2 ; Page 2, paragraphe {paragraph}, phrase 1 ; Page 3, paragraphe {restrictionParagraph}", start, end, []);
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

    private static HatvpDocumentedEmployment? ReadStartedEmployment(string sentence, string interestedParty,
        Regex fullApplicant, DateOnly opinionOn)
    {
        var match = StartedEmployment().Match(sentence);
        if (!match.Success)
            return null;

        var subject = match.Groups["subject"].Value;
        var title = match.Groups["title"].Value;
        var scopedTitle = title + match.Groups["scope"].Value;
        var company = match.Groups["company"].Value;
        var name = match.Groups["name"].Value;
        var description = match.Groups["description"].Value;
        if ((!subject.Equals(interestedParty, StringComparison.OrdinalIgnoreCase) && !fullApplicant.IsMatch(subject)) ||
            GenericPlannedTitle().IsMatch(title) || MultipleOfficeTitles().IsMatch(scopedTitle) || OtherMove().IsMatch(scopedTitle) ||
            EmploymentQualification().IsMatch(scopedTitle) || MoveIntent().IsMatch(scopedTitle) ||
            GenericOrganizationName().IsMatch(name) || AmbiguousCompany().IsMatch(company) ||
            OtherMove().IsMatch(company) || EmploymentQualification().IsMatch(company) ||
            DescribedProjectQualification().IsMatch(description) || EmploymentDescriptionQualification().IsMatch(description) ||
            ReadDate(match.Groups["start"].Value) is not { Precision: "day" } startsOn || startsOn.Value > opinionOn)
            return null;

        return new HatvpDocumentedEmployment(scopedTitle, company, "association", startsOn, "Page 1, paragraphe 1, phrase 2");
    }

    private static HatvpDocumentedEmployment? ReadCurrentGieEmployment(Match match, string preamble, Regex fullApplicant,
        string number, DateOnly opinionOn)
    {
        var title = match.Groups["title"].Value;
        var scopedTitle = title + match.Groups["scope"].Value;
        var employer = match.Groups["company"].Value;
        if (GenericPlannedTitle().IsMatch(title) || OtherMove().IsMatch(scopedTitle) || MoveIntent().IsMatch(scopedTitle) ||
            MultipleOfficeTitles().IsMatch(title) || EmploymentQualification().IsMatch(scopedTitle) ||
            AmbiguousCompany().IsMatch(employer) || GenericOrganizationName().IsMatch(employer) ||
            ReadDate(match.Groups["prior"].Value) is not { Precision: "day" } prior || prior.Value >= opinionOn)
        {
            return null;
        }

        var visa = VisasStart().Match(preamble);
        if (!visa.Success)
            return null;

        var citations = PriorMobilityOpinion().Matches(preamble, visa.Index)
            .Where(citation => ReadDate(citation.Groups["date"].Value)?.Value == prior.Value)
            .ToArray();
        if (citations is not [var citation] || NumberMatches(citation, number) ||
            !fullApplicant.IsMatch(citation.Groups["applicant"].Value))
        {
            return null;
        }

        var acronym = match.Groups["organizationAcronym"];
        return new HatvpDocumentedEmployment(scopedTitle, employer, match.Groups["type"].Value.ToLowerInvariant(), null,
            "Page 1, visas et paragraphe 2, phrases 1 et 2", acronym.Success ? acronym.Value : null);
    }

    private static string[] ReadPriorOpinionReferences(string preamble, Regex fullApplicant, string number, DateOnly opinionOn)
    {
        var visa = VisasStart().Match(preamble);
        if (!visa.Success)
            return [];

        var currentNumber = NormalizeOpinionNumber(number);
        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match citation in PriorApplicantOpinion().Matches(preamble, visa.Index))
        {
            var citedNumber = NormalizeOpinionNumber(citation.Groups["number"].Value);
            if (citedNumber == currentNumber || !fullApplicant.IsMatch(citation.Groups["applicant"].Value) ||
                ReadDate(citation.Groups["date"].Value) is not { Precision: "day" } date || date.Value >= opinionOn)
                continue;

            references.Add(FormattableString.Invariant($"hatvp-mobility-opinion:{citedNumber}:{date.Value:yyyy-MM-dd}"));
        }
        return references.Order(StringComparer.Ordinal).ToArray();
    }

    private static string NormalizeOpinionNumber(string number) =>
        number.ToUpperInvariant().Replace("-A-", "-", StringComparison.Ordinal);

    private static HatvpDocumentedBranch? ReadDocumentedBranch(Match project, HatvpPlannedMove move, string firstPage,
        Lazy<string?> secondPage)
    {
        var name = project.Groups["branchName"];
        var acronym = project.Groups["branchAcronym"];
        if (!name.Success || !acronym.Success || secondPage.Value is not { Length: <= MaxPageCharacters } page)
            return null;

        var text = NormalizePage(page);
        var analysis = BranchAnalysisSection().Match(text);
        if (!analysis.Success)
            return null;

        var parent = Regex.Escape(move.Organization);
        var abbreviation = Regex.Escape(acronym.Value);
        var declaration = new Regex(
            $@"\G(?<paragraph>[1-9][0-9]?)\. (?:Créée en {Year}, l'|L')association {parent} " +
            $@"(?:promeut|a pour objet de|représente|regroupe|rassemble) [^.!?;]{{1,320}}\. " +
            $@"(?:L'|Le |La ){abbreviation} est une branche (?:de |d'){parent}" +
            @"(?: qui a pour objet d(?:e |')(?<purpose>[^.!?;]{1,320}))?\.(?= [1-9][0-9]?(?:\. |\z)|\z)",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Match(text, analysis.Index + analysis.Length);
        // A second use of the abbreviation can change which organization the analysis refers to.
        var abbreviationMention = CaseInsensitive($@"\b{abbreviation}\b");
        if (!declaration.Success || QuotedSpeech().IsMatch(text[..(declaration.Index + declaration.Length)]) ||
            BranchQualification().IsMatch(declaration.Groups["purpose"].Value) ||
            BranchReference().IsMatch(text, declaration.Index + declaration.Length) ||
            abbreviationMention.Matches(firstPage).Count != 1 ||
            CaseInsensitive($@"\b{abbreviation}\b|\b{Regex.Escape(name.Value)}\b").Matches(text).Count != 1)
            return null;

        var paragraph = declaration.Groups["paragraph"].Value;
        return new HatvpDocumentedBranch(name.Value, acronym.Value, move.Organization,
            $"{move.Locator} ; Page 2, paragraphe {paragraph}, phrase 2");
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
            return ReadSuccessiveNamedCabinetOffices(statement, opinionOn, locator);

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
        return OrderedDayPreciseOffices(first, second);
    }

    private static (HatvpFormerOffice First, HatvpFormerOffice Second)? ReadSuccessiveNamedCabinetOffices(
        string statement, DateOnly opinionOn, string locator)
    {
        var terms = SuccessiveNamedCabinetTerms().Match(statement);
        if (!terms.Success)
            return null;

        var title = terms.Groups["title"].Value;
        if (MultipleOfficeTitles().IsMatch(title) || PortfolioContinuation().IsMatch(title) ||
            terms.Groups["portfolio"].Captures.Any(portfolio =>
                OtherReferringCabinetAttribution().IsMatch(portfolio.Value) || PortfolioContinuation().IsMatch(portfolio.Value)))
            return null;

        var first = ReadOffice($"{title} au sein du {terms.Groups["firstCabinet"].Value} {terms.Groups["firstPeriod"].Value}",
            opinionOn, $"{locator}, proposition 1", out _);
        var second = ReadOffice($"{title} au sein du {terms.Groups["secondCabinet"].Value} {terms.Groups["secondPeriod"].Value}",
            opinionOn, $"{locator}, proposition 2", out _);
        if (OrderedDayPreciseOffices(first, second) is not { } offices)
            return null;

        var superseded = ReadOffice(statement, opinionOn, locator, out _, allowCompositeCabinet: true);
        return (offices.First with { SupersededComposite = superseded },
            offices.Second with { SupersededComposite = superseded });
    }

    private static (HatvpFormerOffice First, HatvpFormerOffice Second)? ReadSuccessiveCabinetAppointments(
        string statement, DateOnly opinionOn, string locator)
    {
        var appointments = SuccessiveCabinetAppointments().Match(statement);
        if (!appointments.Success || MultipleOfficeTitles().IsMatch(appointments.Groups["secondTitle"].Value) ||
            appointments.Groups["portfolio"].Captures.Any(portfolio =>
                OtherReferringCabinetAttribution().IsMatch(portfolio.Value) || PortfolioContinuation().IsMatch(portfolio.Value)))
            return null;

        var minister = appointments.Groups["secondMinister"].Value;
        var femaleMinister = minister.StartsWith("Madame ", StringComparison.OrdinalIgnoreCase);
        var femalePronoun = appointments.Groups["ministerPronoun"].Value.Equals("elle", StringComparison.OrdinalIgnoreCase);
        if (femalePronoun != femaleMinister || (appointments.Groups["gender"].Length == 1) != femaleMinister)
            return null;

        var first = ReadOffice($"{appointments.Groups["firstRole"].Value} {appointments.Groups["firstPeriod"].Value}",
            opinionOn, $"{locator}, proposition 1", out _);
        var second = ReadOffice($"{appointments.Groups["secondTitle"].Value} au sein du cabinet de {minister}, " +
            $"alors {appointments.Groups["secondMandate"].Value} {appointments.Groups["secondPeriod"].Value}",
            opinionOn, $"{locator}, proposition 2", out _);
        if (second is not null)
            second = second with { Title = appointments.Groups["secondRole"].Value, Organization = appointments.Groups["secondCabinet"].Value };

        return OrderedDayPreciseOffices(first, second);
    }

    private static (HatvpFormerOffice First, HatvpFormerOffice Second)? OrderedDayPreciseOffices(
        HatvpFormerOffice? first, HatvpFormerOffice? second) =>
        first is { StartsOn.Precision: "day", EndsOn.Precision: "day" }
        && second is { StartsOn.Precision: "day", EndsOn.Precision: "day" }
        && first.EndsOn.Value < second.StartsOn.Value ? (first, second) : null;

    private static HatvpPlannedMove? ReadPlannedMove(Match match, string locator)
    {
        if (!match.Success)
            return null;

        var company = match.Groups["company"].Value.Trim();
        var name = match.Groups["name"];
        var title = match.Groups["title"].Value.Trim();
        var scopedTitle = title + match.Groups["scope"].Value;
        var description = match.Groups["description"];
        var sectorLink = match.Groups["sectorLink"];
        var descriptionWithoutSectorLink = sectorLink.Success
            ? description.Value.Remove(sectorLink.Index - description.Index, sectorLink.Length)
            : description.Value;
        var type = match.Groups["type"];
        var organizationType = type.Success ? type.Value.ToLowerInvariant() : null;
        var collective = match.Groups["collective"].Success;
        var typedCompany = organizationType is "société anonyme" or "société par actions simplifiée";
        var legacySuffix = match.Groups["acronym"].Value;
        var employerFirstAcronym = match.Groups["employerFirstAcronym"];
        var typedEmployerFirstAcronym = employerFirstAcronym.Success && (collective || typedCompany);
        var organizationAcronym = typedEmployerFirstAcronym ? employerFirstAcronym : match.Groups["organizationAcronym"];
        var requiresUnqualifiedProject = IsDescribedCompanyProject(match) || match.Groups["projectTiming"].Success;
        var competingTitles = MultipleOfficeTitles().IsMatch(title) || SequentialProjectTitles().IsMatch(title);
        return AmbiguousCompany().IsMatch(company) || (name.Success && GenericOrganizationName().IsMatch(name.Value.Trim())) ||
            (match.Groups["associationDescription"].Success && type.Value != "Association") ||
            (match.Groups["groupDescription"].Success && organizationType != "groupement d'intérêt économique") ||
            (match.Groups["companyDescription"].Success && !typedCompany) ||
            (match.Groups["coordinatedTitle"].Success && (!typedCompany || !match.Groups["specialization"].Success)) ||
            (requiresUnqualifiedProject && (GenericOrganizationName().IsMatch(company.TrimEnd('+').TrimEnd()) ||
                DescribedProjectQualification().IsMatch($"{company} {scopedTitle} {description.Value}") || competingTitles)) ||
            (sectorLink.Success && MultipleOfficeTitles().IsMatch(description.Value)) ||
            (collective && (GenericOrganizationName().IsMatch(company) || EmploymentQualification().IsMatch(company) ||
                MoveIntent().IsMatch(company) || OtherMove().IsMatch(company) || competingTitles)) ||
            GenericPlannedTitle().IsMatch(title) ||
            MoveIntent().IsMatch($"{scopedTitle} {description.Value}") || OtherMove().IsMatch($"{scopedTitle} {descriptionWithoutSectorLink}")
            ? null : new HatvpPlannedMove(scopedTitle, typedEmployerFirstAcronym ? company : company + legacySuffix,
                locator, organizationType, organizationAcronym.Success ? organizationAcronym.Value : null,
                typedEmployerFirstAcronym && !collective ? company + legacySuffix : null);
    }

    private static bool IsDescribedCompanyProject(Match match) =>
        match.Groups["companyDescription"].Success || match.Groups["sectorLink"].Success || match.Groups["coordinatedTitle"].Success;

    private static Match MatchPlannedSentence(string sentence, bool allowRoleBeforeCompany = false)
    {
        var match = PlannedSentence().Match(sentence);
        if (match.Success)
            return match;

        match = PlannedAssociationInstitute().Match(sentence);
        return match.Success || !allowRoleBeforeCompany ? match : PlannedRoleBeforeCompany().Match(sentence);
    }

    private static bool NumberMatches(Match heading, string catalogueNumber) =>
        // The catalogue includes the A designator for an Avis even when its published title omits it.
        heading.Groups["number"].Value == catalogueNumber ||
        (heading.Groups["kind"].Value.Equals("Avis", StringComparison.OrdinalIgnoreCase) && catalogueNumber.Contains("-A-", StringComparison.Ordinal) &&
         heading.Groups["number"].Value == catalogueNumber.Replace("-A-", "-", StringComparison.Ordinal));

    private static HatvpFormerOffice? ReadReferringCabinet(string referral, string apposition, DateOnly opinionOn, string locator)
    {
        var authority = ReferringCabinetAuthority().Match(referral);
        if (!authority.Success)
            return null;

        var feminine = authority.Groups["article"].Value.Equals("La", StringComparison.OrdinalIgnoreCase);
        var gender = authority.Groups["gender"];
        var delegationGender = authority.Groups["delegationGender"];
        if ((gender.Success && (gender.Length != 0) != feminine) ||
            (delegationGender.Success && (delegationGender.Length != 0) != feminine) ||
            authority.Groups["portfolio"].Captures.Any(portfolio =>
                OtherReferringCabinetAttribution().IsMatch(portfolio.Value) || PortfolioContinuation().IsMatch(portfolio.Value)))
            return null;

        var references = AttachedReferences().Match(apposition);
        var job = ReferringCabinetApposition().Match(references.Success ? apposition[..references.Index] : apposition);
        if (!job.Success)
            return QuotedSpeech().IsMatch(apposition) ? null : ReadEarlierReferringOffice(authority, apposition, opinionOn, locator);

        var title = job.Groups["title"].Value;
        var office = authority.Groups["office"].Value;
        var article = feminine ? "de la" : "du";
        var period = job.Groups["leadingPeriod"] is { Success: true } leading
            ? $" {leading.Value}" : job.Groups["trailingPeriod"].Value;
        return ReadOffice($"{title} au sein du cabinet {article} {office}{period}{references.Value}",
            opinionOn, locator, out _) is { } cabinet ? cabinet with { Title = title } : null;
    }

    private static HatvpFormerOffice? ReadOffice(string sentence, DateOnly opinionOn, string locator,
        out string? datedOfficeRole, bool allowCompositeCabinet = false)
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
        if (role is null || role.Length > 450 || OtherActivity().IsMatch(role) || MoveIntent().IsMatch(role) ||
            (!allowCompositeCabinet && SuccessiveNamedCabinetContinuation().IsMatch(role)))
            return null;

        if (explicitlyOccupied)
            datedOfficeRole = role;

        var cabinet = Cabinet().Match(role);
        if (!cabinet.Success && start is { Precision: "day" } && end is { Precision: "day" } &&
            EditorialCabinetAssignment().Match(role) is { Success: true } editorial && IsUnqualifiedContinuedCabinet(editorial))
            cabinet = editorial;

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

    private static HatvpFormerOffice? ReadRegionalDirector(string referral, string apposition, DateOnly opinionOn, string locator)
    {
        var authority = RegionalCouncilReferral().Match(referral);
        var office = RegionalDirectorApposition().Match(apposition);
        if (!authority.Success || !office.Success)
            return null;

        var start = ReadDate(office.Groups["start"].Value);
        var end = ReadDate(office.Groups["end"].Value);
        return start is { Precision: "day" } && end is { Precision: "day" }
            && start.Value <= end.Value && end.Value <= opinionOn
            ? new HatvpFormerOffice(office.Groups["title"].Value, "région " + authority.Groups["territory"].Value,
                "administrative_assignment", locator, start, end, [])
            : null;
    }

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
    private static string NormalizePage(string page) =>
        Whitespace().Replace(page.Normalize(NormalizationForm.FormC).Replace('’', '\'').Replace('‑', '-'), " ").Trim();

    private static Regex CaseInsensitive(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    [GeneratedRegex($@"\A(?:1 )?(?<kind>Avis|Délibération) n[°º] ?(?<number>{Year}-(?:[A-Z0-9]+-)?[0-9]{{1,6}}) du (?<date>{CalendarDate}) relati(?:f|ve) {HeadingPurpose} de (?<honorific>Madame|Monsieur) (?:(?<given>{NamePart}) )?(?<family>{ApplicantFamilyName}) (?=(?:LE PR[ÉE]SIDENT(?: PAR INT[ÉE]RIM)? DE LA HAUTE AUTORIT[ÉE]|LA HAUTE AUTORIT[ÉE] POUR LA TRANSPARENCE))", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Heading();

    [GeneratedRegex(IntroductionOpening + @"(?<body>.+?) (?:(?<second>2\. )|(?<saisine>I\. La saisine)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Introduction();

    [GeneratedRegex(IntroductionOpening + @"(?<body>(?:(?!^[\p{Zs}\t]*[1-9][0-9]{0,2}\.(?=\s|\z)).)+\.)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.Singleline, 1000)]
    private static partial Regex PaginatedIntroduction();

    // PdfPig emits the publisher's page number on a separate line before the paragraph.
    [GeneratedRegex(@"\A[\p{Zs}\t\r\n]*2[\p{Zs}\t]*\r?\n", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PageTwoNumberLine();

    [GeneratedRegex(@"\G(?: 2\. L'article L\. 124-4 du code général de la fonction publique dispose : « [^«»]{1,1400} »\.)?(?: 1)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ReferralLegalBasis();

    [GeneratedRegex(@"\G[^.]{1,500}\.(?= I\. La saisine\b|(?: 1)?\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraph();

    [GeneratedRegex(@"\ADepuis la cessation de ses fonctions publiques, (?<subject>(?:Madame|Monsieur) [^,;.!?]{1,120}) " +
        $@"a exercé, après avis de la Haute Autorité, plusieurs activités, (?<activities>d'abord {RetrospectiveActivity}, " +
        $@"puis {RetrospectiveActivity})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RetrospectiveCareer();

    [GeneratedRegex($@"\GDepuis (?<start>{Month} {Year}), (?<subject>(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart}){{0,3}})) " +
        $@"a rejoint, en qualité de {PlannedTitle}, (?:le|la) {PlannedOrganization}, {PlannedOrganizationType}" +
        $@"(?: spécialisée (?:dans|en) (?<sector>[^.;!?]{{1,220}}))?, après un avis de compatibilité(?: avec réserves?)? de la Haute Autorité en date du (?<prior>{FullDate})\.(?= |\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraphEmployment();

    [GeneratedRegex($@"\G{NamedOrInterestedSubject} exerce actuellement les fonctions de {PlannedTitle} au sein du {GieType} " +
        $@"{PlannedOrganization}(?: \((?<organizationAcronym>{Acronym})\))?\. Ce projet a fait l'objet d'un avis de compatibilité(?: avec réserves?)? " +
        $@"de la Haute Autorité en date du (?<prior>{FullDate})\.(?= |\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CurrentGieEmployment();

    [GeneratedRegex($@"\G(?: {NamedOrInterestedSubject} souhaite désormais occuper le poste de {PlannedTitle} au sein du même (?<collective>GIE) {PlannedOrganization}" +
        $@"(?:, qui a constitué en {Month} {Year} la société de groupe d'assurance mutuelle {OrganizationName})?\.)?{EndOfSecondParagraph}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GieEmploymentProject();

    [GeneratedRegex(@"\bVu\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex VisasStart();

    [GeneratedRegex($@"(?:\bVu\s*:\s*|(?<=; ))- l'(?<kind>avis) n[°º] ?(?<number>{Year}-(?:[A-Z0-9]+-)?[0-9]{{1,6}}) " +
        $@"du (?<date>{FullDate}) relatif à la mobilité professionnelle de (?<applicant>{NamedMinister})\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PriorMobilityOpinion();

    [GeneratedRegex($@"(?:\bVu\s*:\s*|(?<=; ))- l'avis n[°º] ?(?<number>{Year}-(?:[A-Z0-9]+-)?[0-9]{{1,6}}) " +
        $@"du (?<date>{FullDate}) relatif {HeadingPurpose} de (?<applicant>(?:Madame|Monsieur) (?-i:{NamePart} {ApplicantFamilyName}))\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PriorApplicantOpinion();

    [GeneratedRegex($@"\G(?: (?<subject>l'intéressé(?:e)?|(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart}){{0,3}})) " +
        @"souhaite désormais exercer les fonctions de [\p{L}\p{M}' &,–-]{2,170} au sein de la même société\.)?" +
        @"(?= I\. La saisine\b|(?: 1)?\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EmploymentContinuation();

    [GeneratedRegex($@"\A(?<subject>l'intéressé(?:e)?|(?:Madame|Monsieur) (?-i:{NamePart} {ApplicantFamilyName})) " +
        $@"a commencé à exercer une activité dans le secteur privé,? depuis le " +
        $@"(?<start>{FullDate}),? en qualité de {PlannedTitle} au sein de (?:la |l'){PlannedNamedOrganization}, " +
        $@"association (?:professionnelle )?(?:représentant|regroupant) (?<description>{CompanySector})\.\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex StartedEmployment();

    [GeneratedRegex(@"\b(?:qui|dont|qu'elle|qu'il|lequel|laquelle|il|elle|monsieur|madame|sans|démission\w*|quitt\w*|cess\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EmploymentDescriptionQualification();

    [GeneratedRegex(@"\b(?:mais|puis|sauf|sans|finalement|condition|renonc\w*|souhait\w*|envisag\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EmploymentQualification();

    [GeneratedRegex($@"\G{SecondParagraphIntent}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraphIntentOpening();

    [GeneratedRegex($@"\G{SecondParagraphIntent} {ProjectTiming}(?:de |d')?(?:rejoindre|intégrer|occuper|exercer|devenir)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SecondParagraphProjectOpening();

    [GeneratedRegex($@"\A(?:Le|La) ministre {Portfolio} {ReferralRequest}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MinisterialReferral();

    [GeneratedRegex($@"\A(?:Le président|La présidente) du conseil régional " +
        $@"(?<territory>(?:de l'|de la |du |des |de |d')(?-i:{NamePart}(?: (?:de l'|de la |du |de |d')?{NamePart}){{0,3}})) " +
        $@"{ReferralRequest}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RegionalCouncilReferral();

    [GeneratedRegex($@"\A, (?:administrat(?:eur général|rice générale), )?qui a exercé les fonctions de " +
        $@"(?<title>direct(?:eur général|rice générale) des services) de la région du (?<start>{FullDate}) au (?<end>{FullDate})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RegionalDirectorApposition();

    [GeneratedRegex($@"\A(?<article>Le|La) (?<office>ministre (?<portfolio>{Portfolio})|" +
        $@"(?:ministre délégué(?<delegationGender>e?)|secrétaire d'État) auprès " +
        $@"(?:du Premier ministre|de la Première ministre|{ReferringMinistry} et {ReferringMinistry}|{ReferringMinistry}), " +
        $@"chargé(?<gender>e?) (?<portfolio>{ReferringPortfolio})),? " +
        $@"{ReferralRequest}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ReferringCabinetAuthority();

    [GeneratedRegex($@"\A(?:(?:(?:, )?qui |, ){OfficeVerb}(?:, (?<leadingPeriod>{ReferringCabinetPeriod}),)? {OfficeNoun} |, )" +
        $@"(?<title>conseill(?:er|ère) (?:chargé(?:e)? (?:de l'|de la |du |des ){AdviserDuty}(?: et (?:de l'|de la |du |des ){AdviserDuty})?|" +
        $@"{AdviserDuty}(?:, {AdviserDuty}){{0,6}} et {AdviserDuty})|{CabinetTitle}) " +
        $@"au sein de son cabinet(?(leadingPeriod)|(?<trailingPeriod>,? {ReferringCabinetPeriod}))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ReferringCabinetApposition();

    [GeneratedRegex($@"\b(?:ou|soit|alternativement|auprès|assisté(?:e)?|accompagné(?:e)?|représenté(?:e)?|conjointement|au nom|pour le compte|" +
        $@"délégué(?:e)?|ministres?|secrétaires?|cabinet|préfet|préfète|président(?:e)?|{Director}|{Chief}|commissaire|monsieur|madame|qui|dont)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OtherReferringCabinetAttribution();

    [GeneratedRegex($@"\A, qui exerce les fonctions de (?<role>{PortfolioWord}(?: {PortfolioWord}){{0,16}} au sein (?:{PortfolioPart} )?" +
        $@"(?:du commissariat général (?:au |aux |à la |à l')|du ministère (?:de la |de l'|du |des ))" +
        $@"{PortfolioWord}(?: {PortfolioWord}){{0,10}}) depuis le (?<date>{FullDate})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CurrentPublicAssignment();

    [GeneratedRegex(@"\bcabinets?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CabinetMention();

    [GeneratedRegex($@"\A(?:Précédemment|Auparavant), (?<subject>l'intéressé(?:e)?|(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart})?)) " +
        $@"a (?:exercé|occupé), du (?<start>{FullDate}) au (?<end>{FullDate}), {OfficeNoun} " +
        $@"(?<title>conseill(?:er|ère)(?:(?:,)? {PortfolioWord}){{0,14}}) (?:à|auprès de) (?<minister>{NamedMinister}), (?:alors )?(?<portfolio>ministre {Portfolio})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NamedAdvisoryOffice();

    [GeneratedRegex($@"(?:, | (?:et|ainsi que) )(?:de |d'|également )?(?:{CabinetTitle}|délégué(?:e)?|responsable|commissaire|secrétaire|président(?:e)?|administrat(?:eur|rice)|coord(?:onn|in)at(?:eur|rice)|inspect(?:eur|rice))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MultipleOfficeTitles();

    [GeneratedRegex(@"(?:\A(?:2 )?|(?<= ))II\. ", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ReferralSectionEnd();

    [GeneratedRegex(@"(?:\A(?:2 )?|(?<=\. ))II\. La compatibilité de l'activité envisagée" +
        @"(?: avec les fonctions publiques exercées(?: au cours des trois dernières années)?)? ",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BranchAnalysisSection();

    [GeneratedRegex(@"\b(?:mais|cependant|toutefois|uniquement|seulement|ou|à condition|sous réserve|en revanche)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BranchQualification();

    [GeneratedRegex(@"\b(?:cette|ladite|la) branche\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BranchReference();

    [GeneratedRegex($@"(?:\A(?:2 )?|(?<=\. ))(?<paragraph>[3-9]|[1-9][0-9])\. (?<subject>(?:Madame|Monsieur) (?-i:{NamePart}(?: {NamePart})?)) " +
        @"a occupé un emploi de membre de cabinet ministériel au cours des trois dernières années" +
        @"(?: et l'activité qu'(?:elle|il) souhaite entreprendre est une activité lucrative dans un organisme de droit privé)?\.(?= |\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CabinetConfirmationParagraph();

    [GeneratedRegex(@"lorsqu'elle émane d'un agent occupant ou ayant occupé, au cours des trois dernières années, un emploi de membre de cabinet ministériel\.",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex StatutoryCabinetEmployment();

    [GeneratedRegex($@"(?:\A(?:3 )?|(?<=\. ))(?<paragraph>[1-9][0-9]?)\. En conséquence, la Haute Autorité considère que le projet envisagé par (?<subject>{NamedMinister}) " +
        @"est compatible avec les fonctions publiques qu'(?<pronoun>elle|il) a exercées, sous réserve qu'\k<pronoun> s'abstienne, dans le cadre de sa nouvelle activité professionnelle, " +
        $@"de réaliser toute démarche, y compris de représentation d'intérêts, auprès\s*:\s*- de (?<minister>{NamedMinister}), tant que (?:celle-ci|celui-ci) sera membre du Gouvernement, " +
        @"et des personnes qui étaient membres de son cabinet en même temps qu'\k<pronoun> et qui occupent encore des fonctions publiques\s*; " +
        @"cette réserve vaut, pour chacune des personnes qu'\k<pronoun> vise, jusqu'à l'expiration d'un délai de trois ans suivant la cessation de la relation de travail entre \k<subject> et la personne concernée\s*;",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CabinetColleagueRestriction();

    [GeneratedRegex($@"\A(?<role>{HighCommissionerRole} (?:{Period}|{BetweenPeriod})), a saisi la Haute Autorité(?: pour la transparence de la vie publique)? d'une demande d'avis\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ApplicantApposition();

    [GeneratedRegex(@"\.(?= (?:[A-ZÀ-Ü]|l'intéress)) ", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SentenceBoundary();

    [GeneratedRegex($@"\Ga exercé les mêmes fonctions au sein du cabinet de {NamedMinister}, alors (?<mandate>{Minister})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SameNamedCabinetFunctions();

    [GeneratedRegex($@"\A(?<subject>.+?) souhaite {ProjectTiming}rejoindre (?:la {PlannedOrganizationType} (?<company>{OrganizationName}(?: ?\+)?)|(?:la |l'(?=(?-i:Association) )){PlannedNamedOrganization}|le {PlannedCollectiveType} {PlannedOrganization})" +
        $@"(?<acronym> \((?<employerFirstAcronym>{Acronym})\))?(?:, (?<description>(?:(?<specialization>(?:agence )?spécialisée (?:dans|en))|dont l'objet social est|" +
        $@"(?<associationDescription>association professionnelle qui)) {OrganizationNameCharacters}{{1,180}}|" +
        $@"(?<companyDescription>intervenant dans le secteur (?:du conseil en )?{CompanySector})|" +
        $@"(?<groupDescription>regroupant (?:divers|des) organismes {Portfolio})), |,? )en qualité de (?:{PlannedTitle}|{CoordinatedDirectorTitle})\.\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PlannedSentence();

    [GeneratedRegex($@"\A(?<subject>.+?) souhaite {ProjectTiming}rejoindre, en qualité de {PlannedTitle}, la {PlannedOrganizationType} " +
        $@"(?<company>(?-i:\p{{Lu}})(?:(?! (?:à (?:compter|partir) (?:du|de)|avec effet (?:au|à)|au plus tard|sous réserve|pour une durée|en cas de)\b){OrganizationNameCharacters}){{1,119}})" +
        $@"(?: \((?<organizationAcronym>(?-i:[A-Z][A-Z0-9]{{1,11}}))\))?(?:, (?<description>" +
        $@"spécialisée (?:dans|en) (?:{OrganizationNameCharacters}{{1,180}}|{CompanySectorList})|(?<companyDescription>cabinet de conseil en {CompanySector})))?\.\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PlannedRoleBeforeCompany();

    [GeneratedRegex($@"\A(?<subject>.+?) souhaite rejoindre l'(?<type>(?-i:association)) " +
        $@"(?<company>(?<name>(?-i:\p{{Lu}}){OrganizationNameCharacters}{{0,107}}[\p{{L}}\p{{M}}\p{{Nd}}])) en qualité de " +
        $@"(?<title>directrice générale de l'(?<branchName>(?-i:Institut) {PortfolioPart}))(?<scope> \((?<branchAcronym>(?-i:[A-Z][A-Z0-9]{{1,11}}))\))\.\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PlannedAssociationInstitute();

    [GeneratedRegex($@"\A{CabinetTitle}(?: (?:de|du) cabinet)?(?:, chargé(?:e)? {Portfolio})?,? au sein du cabinet de " +
        $@"(?:Monsieur|Madame) (?:de |du |des |d')?(?-i:{NamePart}(?: (?:de |du |des |d')?{NamePart}){{0,3}}), " +
        $@"lorsque (?:celui|celle)-ci était ministre {Portfolio}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EarlierCabinetPortfolio();

    [GeneratedRegex($@"\Aexerçait auparavant la fonction de {CabinetTitle} au sein du cabinet de (?<minister>{NamedMinister}),? " +
        $@"lorsqu'(?<ministerPronoun>elle|il) était (?<mandate>ministre délégué(?<gender>e?) {Delegation}), " +
        $@"du (?<start>{FullDate}) au (?<end>{FullDate})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EarlierNamedCabinetFunction();

    [GeneratedRegex($@"\A(?<occupation>a), {Period}, (?:exercé|occupé) {OfficeNoun} (?<role>[^,;.!?]+(?: {NamedCabinetAttribution}[^,;.!?]+(?:, [^,;.!?]+)*)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex IntroductoryOffice();

    [GeneratedRegex(NamedCabinetAttribution, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CabinetMinisterAttribution();

    [GeneratedRegex($@"\A relative à l'exercice des fonctions de {PlannedTitle} de la société,? {PlannedOrganization}, à l'état de projet\.\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RequestedMove();

    [GeneratedRegex(@"[«»""“”„‟]", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex QuotedSpeech();

    [GeneratedRegex(@"\b(?:ou|et|société|entreprise|monsieur|madame|titulaire|économie mixte|capitaux publics)\b" +
        @"|\bainsi (?:que\b|qu')|\A(?:X+|Anonyme|Non nommée)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AmbiguousCompany();

    [GeneratedRegex($@"\b(?:à (?:compter|partir) (?:du|de)|avec effet (?:au|à)|au plus tard|pour une durée|depuis|jusqu'(?:au|en|à)|" +
        $@"si|sous (?:réserve|condition)|en cas de|dans l'hypothèse|en attendant|à moins|lorsque|quand|une fois|pourvu|pour autant|" +
        $@"mais|puis|sauf|finalement|condition|renonc\w*|{FullDate})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DescribedProjectQualification();

    [GeneratedRegex(@"\A(?:X+|Anonyme|Non nommée|nationale|régionale|locale|professionnelle|française)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GenericOrganizationName();

    [GeneratedRegex(@"\b(?:souhaite(?:nt|r|rait)?|envisage(?:nt|r|rait)?|projette(?:nt|r|rait)?|rejoindre)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex MoveIntent();

    [GeneratedRegex(@"\bprojets? (?:de (?:création|reprise|reconversion|mobilité)|d'(?:activité|emploi|entreprise|exercice))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NominalProject();

    [GeneratedRegex(@"\bpuis\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SequentialProjectTitles();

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

    [GeneratedRegex($@"\A{OfficeVerb}, (?<firstPeriod>{ReferringCabinetPeriod}), {OfficeNoun} " +
        $@"(?<title>{CabinetTitle}(?: {PortfolioWord}){{0,14}}) au sein du " +
        $@"(?<firstCabinet>cabinet de {NamedMinister}, alors ministre (?<portfolio>{Portfolio})) " +
        $@"puis, (?<secondPeriod>{ReferringCabinetPeriod}), les mêmes fonctions au sein du " +
        $@"(?<secondCabinet>cabinet de {NamedMinister}, alors ministre (?<portfolio>{Portfolio}))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SuccessiveNamedCabinetTerms();

    [GeneratedRegex(@"\b(?:les mêmes fonctions au sein du cabinet\b|puis\s*,)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SuccessiveNamedCabinetContinuation();

    [GeneratedRegex(@"\A, administrat(?:eur|rice) de l'État qui a occupé plusieurs emplois de membre de cabinet ministériel\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SuccessiveCabinetIntroduction();

    [GeneratedRegex($@"\Aa d'abord, (?<firstPeriod>{ExactCabinetPeriod}), exercé les fonctions de " +
        $@"(?<firstRole>conseill(?:er|ère) {AppointmentAdviserDuty}, {AppointmentAdviserDuty} et {AppointmentAdviserDuty} " +
        $@"au sein du cabinet de {NamedMinister}, alors ministre (?<portfolio>{Portfolio})), " +
        $@"puis, (?<secondPeriod>{ExactCabinetPeriod}), celles de " +
        $@"(?<secondRole>(?<secondTitle>conseill(?:er spécial|ère spéciale), en charge de la politique de {PortfolioWord}(?: {PortfolioWord}){{0,3}} " +
        $@"et {PortfolioWord} (?<portfolio>{PortfolioPart})) au sein du (?<secondCabinet>cabinet de (?<secondMinister>{NamedMinister}), " +
        $@"lorsqu'(?<ministerPronoun>elle|il) était (?<secondMandate>ministre délégué(?<gender>e?) auprès " +
        $@"(?:du|de la) ministre (?<portfolio>{Portfolio}) et (?:du|de la) ministre (?<portfolio>{Portfolio}), " +
        $@"chargé\k<gender> (?<portfolio>{Portfolio}))))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SuccessiveCabinetAppointments();

    [GeneratedRegex(@"\b(?:avant|après|puis|lorsque|lorsqu'|depuis|jusqu'|ou|en qualité de|souhait\w*|envisag\w*|projet\w*|rejoin\w*|occup\w*|exerç\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex PortfolioContinuation();

    [GeneratedRegex("(?:[,;] ?| )puis |; ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ConsecutiveOffice();

    [GeneratedRegex($@", puis de {NamedMinister}, alors (?<mandate>{Minister}), {Period}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex EllipticCabinetContinuation();

    [GeneratedRegex(@"\Aancien(?:ne)? (?<role>.+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FormerWithoutDates();

    [GeneratedRegex(@"\b(?:qui|lequel|laquelle|dont|envisag\w*|souhait\w*|pourrait|aurait|exercerait|occuperait|devrait|candidat\w*|société|entreprise|association|privé\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OtherActivity();

    [GeneratedRegex($@"\A{CabinetTitle} (?:(?:{CabinetQualifier} )?au sein du|de|du|au) (?<organization>cabinet (?:de (?:Monsieur|Madame) [^,;]+, alors {Minister}|(?:du|de la) {Minister}|ministériel))\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Cabinet();

    [GeneratedRegex($@"\A{ParliamentaryRole}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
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
