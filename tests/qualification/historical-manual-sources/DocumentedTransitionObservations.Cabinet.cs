using System.Text.RegularExpressions;
using Demotrack.Ingestion;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace Demotrack.Canonical;

internal sealed partial class DocumentedTransitionObservations
{
    private const string ReferenceOnly = "Référence vers la source, conditions de réutilisation de l’éditeur";

    private static readonly CabinetTransition[] CabinetTransitions =
    [
        new("bertrand-bey", "Bertrand", "Bey",
            new Uri("https://www.legifrance.gouv.fr/jorf/article_jo/JORFARTI000046114043"),
            new("hatvp-2023-207", new Uri("https://www.hatvp.fr/wordpress/wp-content/uploads/2023/10/2023-207-Bertrand-Bey.pdf"),
                "Haute Autorité pour la transparence de la vie publique",
                "Délibération n° 2023-207 relative à la mobilité professionnelle de Monsieur Bertrand Bey",
                "2023-207", new DateOnly(2023, 9, 12)),
            "directeur-adjoint du",
            "cabinet de la secrétaire d’État chargée de la citoyenneté",
            new DateOnly(2022, 8, 16), new DateOnly(2023, 5, 31),
            new("assemblee-17-1996-annexe-17",
                new Uri("https://www.assemblee-nationale.fr/dyn/17/rapports/cion_fin/l17b1996-tiii-a17_rapport-fond.pdf"),
                "Assemblée nationale", "Rapport n° 1996, annexe n° 17, Affaires maritimes, pêche et aquaculture",
                "1996", new DateOnly(2025, 10, 23)),
            ReportAnnex: 17, HearingPage: 119,
            Company: "CMA CGM", Siren: "562024422",
            HearingOrganization: "Compagnie maritime d’affrètement – Compagnie générale maritime (CMA – CGM)",
            LaterTitle: "directeur central des relations institutionnelles du groupe CMA – CGM")
    ];

    private async Task AddCabinetTransitionAsync(HttpClient client, CabinetTransition transition, DateTimeOffset collectedAt,
        List<Observation> observations, List<(string Url, string Hash)> dependencies, CancellationToken token)
    {
        var (opinion, opinionPages) = await ReadCabinetPdfAsync(client, transition.Opinion, collectedAt, null, [1], token);
        var (report, reportPages) = await ReadCabinetPdfAsync(client, transition.Report, collectedAt,
            transition.Report.Date, [1, transition.HearingPage], token);

        static string Literal(string text) => Regex.Escape(Normalize(text));
        var name = $@"(?<given>{Literal(transition.GivenName)}) (?<family>{Literal(transition.FamilyName)})";
        var opinionDate = Literal(FrenchDate(transition.Opinion.Date));
        var formerTitle = $"{transition.FormerTitlePrefix} {transition.Cabinet}";
        var startsOn = Literal(FrenchDate(transition.StartsOn));
        var endsOn = Literal(FrenchDate(transition.EndsOn));
        var companyName = Literal(transition.Company);
        var opinionNumber = Literal(transition.Opinion.Number);

        var opinionHeading = RequireCabinetMatch(opinionPages[0],
            $@"\bDélibération n°\s*{opinionNumber} du {opinionDate} relative à la mobilité professionnelle de Monsieur {name}\b",
            opinion, "titre de la délibération");
        var introduction = RequireCabinetMatch(opinionPages[0],
            @"Rend l'avis suivant\s*:\s*1\.\s*(?<paragraph>.+?)\s*I\.\s*La saisine\b", opinion, "paragraphe 1");
        var paragraph = introduction.Groups["paragraph"].Value;
        var former = RequireCabinetMatch(paragraph,
            $@"\bde Monsieur {name}, {Literal(formerTitle)} du {startsOn} au {endsOn}\.", opinion, "fonction au cabinet et dates");
        RequireCabinetMatch(paragraph,
            $@"\bL'intéressé souhaite rejoindre la société anonyme \(SA\) {companyName} en qualité de [^.]+ chargé des relations institutionnelles\b",
            opinion, "employeur envisagé et objet de la mobilité");

        var reportDate = Literal(FrenchDate(transition.Report.Date));
        var reportNumber = Literal(transition.Report.Number);
        RequireCabinetMatch(reportPages[0],
            $@"\bN°\s*{reportNumber}\b.+?\bEnregistré à la Présidence de l'Assemblée nationale le {reportDate}\..+?\bANNEXE N°\s*{transition.ReportAnnex}\b",
            report, "numéro, date d’enregistrement et annexe");
        var hearings = RequireCabinetMatch(reportPages[1],
            @"\bLISTE DES PERSONNES AUDITIONNÉES PAR LE RAPPORTEUR SPÉCIAL\s*\(par ordre chronologique\)\s*(?<list>.+)\z",
            report, "liste des personnes auditionnées");
        var hearingOrganization = Literal(transition.HearingOrganization);
        var laterTitle = $@"(?<title>{Literal(transition.LaterTitle)})";
        var later = RequireCabinetMatch(hearings.Groups["list"].Value,
            $@"\b{hearingOrganization}\s*\*?\s*:\s*[–-]\s*M\.\s*{name},\s*{laterTitle}\s*;",
            report, "identité et fonction dans la rubrique de la société");
        var givenName = opinionHeading.Groups["given"].Value;
        var familyName = opinionHeading.Groups["family"].Value;
        if (former.Groups["given"].Value != givenName || former.Groups["family"].Value != familyName ||
            later.Groups["given"].Value != givenName || later.Groups["family"].Value != familyName)
            throw new InvalidDataException($"Les pièces de {transition.Id} ne nomment pas la même personne.");

        var company = await enterprises.ReadAsync(transition.Siren, token);
        if (company is null || company.Siren != transition.Siren ||
            ObservationNames.Normalize(company.Denomination) != ObservationNames.Normalize(transition.Company))
            throw new InvalidDataException($"L’Annuaire des Entreprises ne confirme pas l’unité légale de {transition.Id}.");

        var proof = company.Document;
        var registry = new ObservationDocument($"{Source}:document:entreprises:{company.Siren}", proof.Sha256,
            proof.Producer, proof.Title, proof.Url, proof.License, collectedAt, null, proof.Sha256);
        var personKey = $"{Source}:person:{transition.Id}";
        var cabinetKey = $"{Source}:org:{transition.Id}:cabinet";
        var companyKey = $"{Source}:org:{transition.Id}:siren:{company.Siren}";
        var formerKey = $"{Source}:position:{transition.Id}:cabinet";
        var laterKey = $"{Source}:position:{transition.Id}:institutional-relations";
        var jorf = transition.JorfArticle.AbsoluteUri;
        var jorfWithdrawal = new ObservationWithdrawalKey("document", jorf);
        var identityWithdrawal = new ObservationWithdrawalKey("observation", personKey);
        var opinionWithdrawal = new ObservationWithdrawalKey("document", opinion.Url);
        var reportWithdrawal = new ObservationWithdrawalKey("document", report.Url);
        var registryWithdrawal = new ObservationWithdrawalKey("document", registry.Url);

        observations.Add(new PersonObservation(new ObservationEvidence(personKey, "Page 1, titre et paragraphe 1",
            "official_record", transition.Opinion.Date, [jorf], WithdrawalKeys: [opinionWithdrawal, jorfWithdrawal], Document: opinion),
            personKey, givenName, familyName));
        observations.Add(new OrganizationObservation(new ObservationEvidence(cabinetKey, "Page 1, paragraphe 1, cabinet",
            "official_record", transition.Opinion.Date, [jorf],
            WithdrawalKeys: [opinionWithdrawal, jorfWithdrawal, identityWithdrawal], Document: opinion),
            cabinetKey, char.ToUpperInvariant(transition.Cabinet[0]) + transition.Cabinet[1..],
            "documented_organization", "public", "cabinet ministériel", [], []));
        observations.Add(new PositionObservation(new ObservationEvidence(formerKey, "Page 1, paragraphe 1, fonction et dates",
            "official_record", transition.Opinion.Date, [jorf],
            WithdrawalKeys: [opinionWithdrawal, jorfWithdrawal, identityWithdrawal], Document: opinion),
            personKey, cabinetKey, formerTitle, "ministerial_cabinet", "ended",
            transition.StartsOn, transition.EndsOn, "day", "day", IsoDate(transition.StartsOn), IsoDate(transition.EndsOn)));
        observations.Add(new OrganizationObservation(new ObservationEvidence(companyKey, EntrepriseRecord.Locator,
            "official_record", null, [], WithdrawalKeys: [registryWithdrawal], Document: registry),
            companyKey, company.Denomination, "documented_organization", "private", "société", [], [$"siren:{company.Siren}"]));
        observations.Add(new PositionObservation(new ObservationEvidence(laterKey,
            $"Page {transition.HearingPage}, liste des personnes auditionnées, rubrique {transition.Company}",
            "official_record", transition.Report.Date, [], WithdrawalKeys:
            [
                reportWithdrawal, registryWithdrawal, new("document", registry.ExternalId),
                opinionWithdrawal, new("document", opinion.ExternalId), jorfWithdrawal, identityWithdrawal
            ], Document: report),
            personKey, companyKey, later.Groups["title"].Value, "institutional_relations", "observed_current",
            SourcePublishedOn: transition.Report.Date));

        dependencies.AddRange([(opinion.Url, opinion.Sha256), (report.Url, report.Sha256), (registry.Url, registry.Sha256)]);
    }

    private static Match RequireCabinetMatch(string text, string pattern, ObservationDocument document, string locator)
    {
        var matches = Regex.Matches(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return matches.Count == 1 ? matches[0] :
            throw new InvalidDataException($"Le passage documentaire de {document.ExternalId} est introuvable ou ambigu ({locator}).");
    }

    private static async Task<(ObservationDocument Document, string[] Pages)> ReadCabinetPdfAsync(HttpClient client,
        CabinetPdf source, DateTimeOffset collectedAt, DateOnly? publishedOn, int[] pages, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await ReadOfficialAsync(client, source.Url, "application/pdf", timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
        if (pages.Max() > pdf.NumberOfPages)
            throw new InvalidDataException($"La pagination de {source.Id} ne contient pas les passages attendus.");

        var hash = Digest(payload);
        var document = new ObservationDocument($"{Source}:document:{source.Id}", hash, source.Producer, source.Title,
            source.Url.AbsoluteUri, ReferenceOnly, collectedAt, publishedOn, hash);
        return (document, pages.Select(number => Normalize(ContentOrderTextExtractor.GetText(pdf.GetPage(number), true))).ToArray());
    }

    [GeneratedRegex(@"\A/wordpress/wp-content/uploads/[0-9]{4}/[0-9]{2}/[0-9]{4}-[0-9]+-[A-Za-z0-9-]+\.pdf\z")]
    private static partial Regex HatvpOpinionPath();

    [GeneratedRegex(@"\A/dyn/[0-9]+/rapports/cion_fin/l[0-9]+b[0-9]+-tiii-a[0-9]+_rapport-fond\.pdf\z")]
    private static partial Regex AssemblyReportPath();

    private sealed record CabinetTransition(string Id, string GivenName, string FamilyName, Uri JorfArticle,
        CabinetPdf Opinion, string FormerTitlePrefix, string Cabinet, DateOnly StartsOn, DateOnly EndsOn,
        CabinetPdf Report, int ReportAnnex, int HearingPage, string Company, string Siren,
        string HearingOrganization, string LaterTitle);

    private sealed record CabinetPdf(string Id, Uri Url, string Producer, string Title, string Number, DateOnly Date);
}
