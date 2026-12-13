using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeHearingConnectorTests
{
    [Fact]
    public async Task Catalogue_UsesCivilDepositAndKeepsActualWebPublicationForEachDivision()
    {
        var archive = Archive(
            ("RAPPANR5L17B0102", Document("RAPPANR5L17B0102", "RAPP", "2024-10-17T00:00:00.000+02:00", null)),
            ("AVISANR5L17B0101", Document("AVISANR5L17B0101", "AVIS", "2024-10-16T00:00:00.000+02:00", null,
                Document("AVISANR5L17B0101-tI", "AVIS", "2024-10-16T00:00:00.000+02:00", "2024-11-04T21:20:00.000+01:00",
                    new[]
                    {
                        Document("AVISANR5L17B0101-tI-a7", null, "2024-10-16T00:00:00.000+02:00", null),
                        Document("AVISANR5L17B7777-tI", "AVIS", "2024-10-16T00:00:00.000+02:00", null)
                    }))),
            ("PIONANR5L17B0103", Document("PIONANR5L17B0103", "PION", "2024-10-16T00:00:00.000+02:00", null)),
            ("RAPPSNR5S000B0104", Document("RAPPSNR5S000B0104", "RAPP", "2024-10-16T00:00:00.000+02:00", null)));
        var handler = new FixtureHttpHandler(request =>
        {
            Assert.Equal(AssembleeHearingConnector.CatalogueUrl, request.RequestUri);
            return new ByteArrayContent(archive);
        });
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);
        var day = new DateOnly(2024, 10, 16);

        var reports = await connector.ReadCatalogueAsync(day, day, CancellationToken.None);

        Assert.Equal(["AVISANR5L17B0101", "AVISANR5L17B0101-tI", "AVISANR5L17B0101-tI-a7"],
            reports.Select(report => report.Key));
        Assert.All(reports, report => Assert.Equal(day, report.DepositDate));
        Assert.Null(reports[0].PublishedAt);
        Assert.Equal("2024-11-04T21:20:00.0000000+01:00", reports[1].PublishedAt?.ToString("O"));
        Assert.Equal("Rapport AVISANR5L17B0101-tI", reports[1].Title);
        Assert.Equal("https://www.assemblee-nationale.fr/dyn/opendata/AVISANR5L17B0101-tI.html", reports[1].HtmlUrl.AbsoluteUri);
        Assert.Null(reports[2].PublishedAt);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => connector.ReadCatalogueAsync(day, day.AddDays(31), CancellationToken.None));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task RecentCatalogueUsesWebPublicationEvenWhenTheReportWasDepositedEarlier()
    {
        var archive = Archive(
            ("RAPPANR5L17B0101", Document("RAPPANR5L17B0101", "RAPP", "2024-10-16T00:00:00.000+02:00",
                "2024-11-03T23:20:00.000+00:00", new[]
                {
                    Document("RAPPANR5L17B0101-COMPA", "RAPP", "2024-10-16T00:00:00.000+02:00", "2024-11-04T20:00:00.000+01:00")
                })),
            ("RAPPANR5L17B0102", Document("RAPPANR5L17B0102", "RAPP", "2024-11-04T00:00:00.000+01:00", null)),
            ("RAPPANR5L17B0103", Document("RAPPANR5L17B0103", "RAPP", "2024-10-17T00:00:00.000+02:00",
                "2024-11-03T22:00:00.000+01:00")),
            ("RAPPANR5L17B0104", Document("RAPPANR5L17B0104", "RAPP", "2024-09-10T00:00:00.000+02:00", "inconnue")));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => new ByteArrayContent(archive)), TimeProvider.System);
        var publicationDay = new DateOnly(2024, 11, 4);

        var catalogue = await connector.ReadPublishedCatalogueAsync(publicationDay, publicationDay, CancellationToken.None);
        var report = Assert.Single(catalogue.Reports);

        Assert.Equal("RAPPANR5L17B0101", report.Key);
        Assert.Equal(new DateOnly(2024, 10, 16), report.DepositDate);
        Assert.Equal("2024-11-03T23:20:00.0000000+00:00", report.PublishedAt?.ToString("O"));
        Assert.Equal(["RAPPANR5L17B0104"], catalogue.InvalidPublications);
    }

    [Theory]
    [InlineData("16 octobre 2024")]
    [InlineData("16octobre 2024")]
    public async Task NumberedHearingAppendixProvesDashedRolesUnderABoldOrganization(string registrationDate)
    {
        var html = ReportHtml("""
            <p><a id="hearing"></a><strong>Annexe n° 2 :liste des personnes auditionnées par le rapporteur</strong></p>
            <p class="assnatANAnnexe">&nbsp;</p>
            <p class="assnatANTexte"><strong>Ministère fictif :</strong></p>
            <p class="assnatANTexte">– M. Paul Martin, chef de la mission des conventions ;</p>
            <p class="assnatANTexte">– Mme Sarah Moreau, directrice juridique de Société extérieure ;</p>
            <p class="assnatANTexte"><strong>Contributions écrites</strong></p>
            <p class="assnatANTexte"><strong>Organisation extérieure :</strong></p>
            <p class="assnatANTexte">– Mme Marie Gérard, présidente.</p>
            """, date: registrationDate);
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(Encoding.UTF8.GetBytes(html))),
            TimeProvider.System);
        const string key = "AVISANR5L17B0101";
        var report = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16), null);

        var affiliation = Assert.Single((await connector.ReadReportAsync(key, report, CancellationToken.None)).Affiliations);

        Assert.Equal(new AssembleeHearingAffiliation("Ministère fictif", "Paul Martin", "chef de la mission des conventions",
            $"{key}#hearing / annexe 1 / paragraphe 3", "– M. Paul Martin, chef de la mission des conventions ;"), affiliation);
    }

    [Fact]
    public async Task Report_ProvesOnlyNamedRolesInExplicitStandaloneHearingBlocks()
    {
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a href="#hearing">Liste des personnes auditionnées</a></p>
            <p><strong>Société Sommaire</strong></p><p>M. Adam Martin, directeur</p>
            <p class="assnatAN1PARTIE"><a id="ignored"></a><a id="hearing">LISTE DES PERSONNES AUDITIONNÉES</a></p>
            <p>M. Ernest Manuel, directeur</p>
            <p style="margin-top:18pt"><span style="font-weight:bold">Atelier fictif</span><strong>&nbsp;*</strong></p>
            <p><span>M.</span><span>&nbsp;</span><span>Gaël d’Arcy, responsable des affaires publiques France et Europe</span></p>
            <p>Mme Sarah d’Aubrac, directrice juridique, chargée des contrats</p>
            <p>Un paragraphe interrompt le bloc</p>
            <p>Mme Suzanne Guérin, directrice</p>
            <p><strong>Audition commune</strong></p>
            <p>Mme Agathe Morel, responsable juridique</p>
            <p><strong>Table-ronde de la filière fictive</strong></p>
            <p>M. Jacob Fabre, président</p>
            <p><strong>Entreprise Alpha et Entreprise Bêta</strong></p>
            <p>Mme Pauline Robert, cheffe de projet</p>
            <p><strong>Groupe fictif</strong></p>
            <p>M. Oscar Nicolas, directeur chez Société extérieure</p>
            <p>Mme Claudine Dupont, directrice exécutive de Société extérieure</p>
            <p>M. Louis Dupont, président de COSMO</p>
            <p>Mme Maëlle Mathieu, responsable du comité et directrice financière</p>
            <p>M. Nom, directeur des études</p>
            <p><strong>Contributions écrites</strong></p>
            <p><strong>Entreprise extérieure</strong></p>
            <p>Mme Elsa Denis, directrice de la communication</p>
            """, division: "<p>TOME I</p>");
        const string key = "AVISANR5L17B0101-tI";
        var observed = new AssembleeHearingReport(key, "Rapport fictif", new DateOnly(2024, 10, 16),
            new DateTimeOffset(2024, 11, 4, 21, 20, 0, TimeSpan.FromHours(1)));
        var bytes = Encoding.UTF8.GetBytes(html);
        var handler = new FixtureHttpHandler(request =>
        {
            Assert.Equal(observed.HtmlUrl, request.RequestUri);
            return HtmlContent(bytes);
        });
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);

        var result = await connector.ReadReportAsync(key, observed, CancellationToken.None);

        Assert.Equal(observed, result.Report);
        Assert.Equal(observed.HtmlUrl.AbsoluteUri, result.Document.Url);
        Assert.Equal(observed.PublishedAt?.ToString("O"), result.Document.PublishedAt);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), result.Document.Sha256);
        Assert.Collection(result.Affiliations,
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Atelier fictif", "Gaël d’Arcy", "responsable des affaires publiques France et Europe",
                    $"{key}#hearing / annexe 1 / paragraphe 3",
                    "M. Gaël d’Arcy, responsable des affaires publiques France et Europe"), affiliation),
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Atelier fictif", "Sarah d’Aubrac", "directrice juridique, chargée des contrats",
                    $"{key}#hearing / annexe 1 / paragraphe 4", "Mme Sarah d’Aubrac, directrice juridique, chargée des contrats"), affiliation));
        await Assert.ThrowsAsync<ArgumentException>(
            () => connector.ReadReportAsync("AVISANR5L17B0101/../evil", observed, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(
            () => connector.ReadReportAsync("RAPPANR5L17B0102", observed, CancellationToken.None));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task Report_ReadsTheAnchoredRapporteurAndSpecialCommissionAppendices()
    {
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="old"></a><a id="rapporteurs">PERSONNES ENTENDUES PAR LES RAPPORTEURS</a></p>
            <p><span style="font-weight:bold; text-decoration:underline">Mercredi 27 novembre 2024</span></p>
            <ul><li><span style="font-family:'Times New Roman'; font-weight:bold">Fédération professionnelle fictive</span></li></ul>
            <p><span><span><span style="font-family:Symbol">&#xF0BE;</span></span><span>&nbsp;&nbsp; </span></span>Mme&nbsp;Marie Laurent, directrice juridique</p>
            <p><span><span style="font-family:Symbol">&#xF0BE;</span><span>&nbsp; </span></span><span>Mme</span>&nbsp;Louise Brun, directrice des affaires publiques</p>
            <h2 id="commission">PERSONNES ENTENDUES PAR LA COMMISSION SPÉCIALE</h2>
            <ul><li><strong>Table ronde des syndicats de salariés</strong></li></ul>
            <p><span style="font-weight:bold">Union professionnelle fictive</span></p>
            <p><span style="font-family:Symbol">&#xF0BE;</span> M. Robin Renard, secrétaire confédéral</p>
            """);
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(Encoding.UTF8.GetBytes(html))),
            TimeProvider.System);
        const string key = "AVISANR5L17B0101";
        var observed = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16), null);

        var result = await connector.ReadReportAsync(key, observed, CancellationToken.None);

        Assert.Collection(result.Affiliations,
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Fédération professionnelle fictive", "Marie Laurent", "directrice juridique",
                    $"{key}#rapporteurs / annexe 1 / paragraphe 2", "\uF0BE Mme Marie Laurent, directrice juridique"), affiliation),
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Fédération professionnelle fictive", "Louise Brun", "directrice des affaires publiques",
                    $"{key}#rapporteurs / annexe 1 / paragraphe 3", "\uF0BE Mme Louise Brun, directrice des affaires publiques"), affiliation),
            affiliation => Assert.Equal(
                new AssembleeHearingAffiliation("Union professionnelle fictive", "Robin Renard", "secrétaire confédéral",
                    $"{key}#commission / annexe 2 / paragraphe 2", "\uF0BE M. Robin Renard, secrétaire confédéral"), affiliation));
    }

    [Fact]
    public async Task Report_RejectsUnscopedPeopleAndEndsSymbolAppendixAtWrittenContributions()
    {
        const string person = "<p><span style=\"font-family:Symbol\">&#xF0BE;</span> Mme Marie Laurent, directrice juridique</p>";
        const string organization = "<ul><li><strong>France Datacenter</strong></li></ul>";
        var html = ReportHtml($"""
            <p class="assnatAN1PARTIE"><a href="#rapporteurs">PERSONNES ENTENDUES PAR LES RAPPORTEURS</a></p>
            {organization}{person}
            <h2>PERSONNES ENTENDUES PAR LA COMMISSION SPÉCIALE</h2>
            {organization}{person}
            <p class="assnatAN1PARTIE"><a id="rapporteurs">PERSONNES ENTENDUES PAR LES RAPPORTEURS</a></p>
            {organization}
            <p><span style="font-family:Arial">&#xF0BE;</span> Mme Marie Laurent, directrice juridique</p>
            {organization}
            <p><span style="font-family:Symbol">—</span> Mme Marie Laurent, directrice juridique</p>
            {organization}
            <p>Mme Marie Laurent, directrice juridique</p>
            {organization}
            <p><span style="font-family:Symbol">&#xF0BE;</span> M. Régis Castagné, membre du conseil d’administration de France Datacenter, directeur général de France Equinix</p>
            <p><span style="font-family:Symbol">&#xF0BE;</span> M. Jean Robert, chargé des relations institutionnelles, cabinet Extérieur</p>
            <p><span style="font-family:Symbol">&#xF0BE;</span> M. Jean Robert, responsable des affaires publiques Société Extérieure</p>
            <p><strong>Mercredi 27 novembre 2024</strong></p>{person}
            {organization}
            <ul><li><strong>Table ronde des entreprises</strong></li></ul>{person}
            {organization}
            <ul><li><strong>Société Alpha</strong></li><li><strong>Société Bêta</strong></li></ul>{person}
            <p><strong>Contributions écrites</strong></p>
            {organization}{person}
            """);
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(Encoding.UTF8.GetBytes(html))),
            TimeProvider.System);
        const string key = "AVISANR5L17B0101";
        var observed = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16), null);

        var result = await connector.ReadReportAsync(key, observed, CancellationToken.None);

        Assert.Empty(result.Affiliations);
    }

    [Fact]
    public async Task Report_AcceptsACompleteReportWithNoApplicableAppendix()
    {
        var html = ReportHtml("<p>La commission a examiné le projet de loi.</p>", kind: "RAPPORT", laterBody: true,
            division: "<p>TOME III</p><p>ANNEXE N° 7</p>");
        var handler = new FixtureHttpHandler(_ => HtmlContent(Encoding.UTF8.GetBytes(html)));
        var connector = new AssembleeHearingConnector(handler, TimeProvider.System);
        const string key = "RAPPANR5L17B0101-tIII-a7";
        var observed = new AssembleeHearingReport(key, "Rapport fictif", new DateOnly(2024, 10, 16), null);

        var result = await connector.ReadReportAsync(key, observed, CancellationToken.None);

        Assert.Equal(observed, result.Report);
        Assert.Empty(result.Affiliations);
    }

    [Fact]
    public async Task InformationReport_RequiresTheWitnessToNameTheGroupInTheirRole()
    {
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">Liste des personnes auditionnées<br />par le rapporteur spécial</a></p>
            <p class="assnatANTexte"><strong>– Groupe Boréal&nbsp;*</strong></p>
            <p class="assnatANTexte">M. Paul Martin, directeur général de Studio Boréal</p>
            <p class="assnatANTexte">Mme Sarah Dubois, responsable des affaires publiques du groupe Boréal</p>
            <p class="assnatANTexte">Mme Anne Bernard, conseillère juridique</p>
            <p class="assnatANTexte">Mme Jeanne Lambert, directrice des affaires publiques du groupe Azur</p>
            <p class="assnatANTexte">Mme Alice Leroy, directrice générale d’une filiale du groupe Boréal</p>
            <p class="assnatAN1PARTIE"><a id="contributions">Contributions écrites</a></p>
            <p class="assnatANTexte">M. Jean Dupont, conseiller juridique du groupe Boréal</p>
            """, kind: "RAPPORT D’INFORMATION");
        var raw = Encoding.UTF8.GetBytes(html);
        var connector = new AssembleeHearingConnector(
            new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        const string key = "RINFANR5L17B0101";
        var report = new AssembleeHearingReport(key, "Rapport d’information fictif", new DateOnly(2024, 10, 16), null);

        var affiliation = Assert.Single((await connector.ReadReportAsync(key, report, CancellationToken.None)).Affiliations);

        Assert.Equal("Groupe Boréal", affiliation.Organization);
        Assert.Equal("Sarah Dubois", affiliation.RawName);
        Assert.Equal("responsable des affaires publiques", affiliation.Role);
        Assert.Equal($"{key}#hearing / annexe / paragraphe 3", affiliation.Locator);

        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw));
        var captured = await connector.ReadForAnalysisAsync(report, sha256, "hearing", new HashSet<int> { 1, 3 },
            CancellationToken.None);

        Assert.Collection(captured.Paragraphs,
            heading => Assert.Equal(new AssembleeHearingParagraph(1, $"{key}#hearing / annexe / paragraphe 1",
                "– Groupe Boréal *"), heading),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(3, affiliation.Locator,
                "Mme Sarah Dubois, responsable des affaires publiques du groupe Boréal"), paragraph));
    }

    [Fact]
    public async Task InformationReportCaptureStopsAtAParagraphWithItsOwnId()
    {
        var raw = Encoding.UTF8.GetBytes(ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">Liste des personnes auditionnées par le<br />rapporteur spécial</a></p>
            <p><strong>– Groupe Boréal</strong></p>
            <p id="outside"></p>
            <p>Mme Sarah Dubois, responsable des affaires publiques du groupe Boréal</p>
            """, kind: "RAPPORT D’INFORMATION"));
        var connector = new AssembleeHearingConnector(
            new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        const string key = "RINFANR5L17B0101";
        var report = new AssembleeHearingReport(key, "Rapport d’information fictif", new DateOnly(2024, 10, 16), null);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw));

        var affiliation = Assert.Single((await connector.ReadReportAsync(key, report, CancellationToken.None)).Affiliations);
        Assert.Equal($"{key}#hearing / annexe / paragraphe 3", affiliation.Locator);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256, "hearing", new HashSet<int> { 2, 3 },
            CancellationToken.None)).Paragraphs);
    }

    [Theory]
    [InlineData("", "hearing", "annexe")]
    [InlineData("hearing", "title", "annexe 1")]
    public async Task InformationReportCaptureKeepsTheStandardAnchorAndApprovedNotes(
        string headingId, string linkId, string headingLocator)
    {
        var raw = Encoding.UTF8.GetBytes(ReportHtml($"""
            <p id="{headingId}" class="assnatAN1PARTIE"><a id="{linkId}">Liste des personnes auditionnées<br />par le rapporteur spécial</a></p>
            <p><strong>– Groupe Boréal</strong></p>
            <p><a id="bullet"></a>– M. Paul Martin, chef de la mission (<a id="ref-a"></a><a href="#note-a">[1]</a>)</p>
            <div id="note-a"><p class="assnatFootnoteText">(<a href="#ref-a">[1]</a>) Pour la mission temporaire</p></div>
            """, kind: "RAPPORT D’INFORMATION"));
        var connector = new AssembleeHearingConnector(
            new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        const string key = "RINFANR5L17B0101";
        var report = new AssembleeHearingReport(key, "Rapport d’information fictif", new DateOnly(2024, 10, 16), null);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw));
        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("hearing", new HashSet<int> { 1, 2 }, Notes: new HashSet<string> { "note-a" })], CancellationToken.None);

        Assert.Collection(captured.Paragraphs,
            heading => Assert.Equal(new AssembleeHearingParagraph(1, $"{key}#hearing / {headingLocator} / paragraphe 1",
                "– Groupe Boréal"), heading),
            paragraph =>
            {
                Assert.Equal($"{key}#hearing / annexe 1 / paragraphe 2", paragraph.Locator);
                Assert.Equal(new AssembleeHearingNote("note-a", "Pour la mission temporaire", "[1]"), Assert.Single(paragraph.Notes!));
            });
    }

    [Fact]
    public async Task InformationReport_AGroupHeadingAloneDoesNotEstablishEmployment()
    {
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">Liste des personnes auditionnées</a></p>
            <p><strong>Groupe Boréal</strong></p>
            <p>Mme Anne Bernard, conseillère juridique</p>
            <p>M. Paul Martin, responsable des affaires publiques du groupe Boréal</p>
            """, kind: "RAPPORT D’INFORMATION");
        var connector = new AssembleeHearingConnector(
            new FixtureHttpHandler(_ => HtmlContent(Encoding.UTF8.GetBytes(html))), TimeProvider.System);
        const string key = "RINFANR5L17B0101";
        var report = new AssembleeHearingReport(key, "Rapport d’information fictif", new DateOnly(2024, 10, 16), null);

        var affiliation = Assert.Single((await connector.ReadReportAsync(key, report, CancellationToken.None)).Affiliations);

        Assert.Equal("Groupe Boréal", affiliation.Organization);
        Assert.Equal("Paul Martin", affiliation.RawName);
        Assert.Equal("responsable des affaires publiques", affiliation.Role);
    }

    [Fact]
    public async Task CaptureUsesOnlyApprovedParagraphsOfTheExactAnnex()
    {
        const string key = "AVISANR5L17B0101";
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">LISTE DES PERSONNES AUDITIONNÉES</a></p>
            <p><strong>Agence fictive</strong></p>
            <p>M. Paul Martin, chef de la mission</p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            <p>Contributions écrites :</p>
            <p>M. Louis Brun, directeur</p>
            """);
        var raw = Encoding.UTF8.GetBytes(html);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw));
        var report = new AssembleeHearingReport(key, "Rapport fictif", new DateOnly(2024, 10, 16),
            new DateTimeOffset(2024, 10, 18, 20, 0, 0, TimeSpan.FromHours(2)));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);

        var captured = await connector.ReadForAnalysisAsync(report, sha256, "hearing", new HashSet<int> { 1, 3 },
            CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(sha256, captured.Document.Sha256);
        Assert.Collection(captured.Paragraphs,
            paragraph => Assert.Equal(new AssembleeHearingParagraph(1, $"{key}#hearing / annexe 1 / paragraphe 1",
                "Agence fictive"), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(3, $"{key}#hearing / annexe 1 / paragraphe 3",
                "Mme Sarah Laurent, directrice juridique"), paragraph));
        Assert.Equal(["Number", "Locator", "Text"], JsonSerializer.SerializeToElement(captured.Paragraphs[0])
            .EnumerateObject().Select(property => property.Name));
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256, "hearing", new HashSet<int> { 5 },
            CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, new string('0', 64), "hearing", new HashSet<int> { 1 },
            CancellationToken.None)).Paragraphs);
    }

    [Fact]
    public async Task CaptureAttachesOnlyApprovedFootnotesAndPreservesTheParagraphCoordinates()
    {
        var (connector, report, sha256) = ReportWithHearingNotes("""
            <div id="note-a"><p class="assnatFootnoteText">(<a href="#ref-a">[1]</a>)&nbsp;À compter du 1<span>er</span> novembre 2026</p></div>
            <div id="note-b"><p class="assnatFootnoteText">(<a href="#ref-b">[2]</a>)&nbsp;Jusqu’au 30 octobre 2026</p></div>
            <div id="note-c"><p>Note non autorisée</p></div>
            """);
        var numbers = new HashSet<int> { 1, 2, 3 };
        var baseline = await connector.ReadForAnalysisAsync(report, sha256, "hearing", numbers, CancellationToken.None);
        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("hearing", numbers, Notes: new HashSet<string> { "note-b", "note-a" })], CancellationToken.None);

        Assert.Equal(JsonSerializer.Serialize(baseline.Paragraphs),
            JsonSerializer.Serialize(captured.Paragraphs.Select(paragraph => paragraph with { Notes = null })));
        Assert.Collection(captured.Paragraphs,
            paragraph => Assert.Null(paragraph.Notes),
            paragraph => Assert.Equal(new AssembleeHearingNote("note-a", "À compter du 1er novembre 2026", "[1]"), Assert.Single(paragraph.Notes!)),
            paragraph => Assert.Equal(new AssembleeHearingNote("note-b", "Jusqu’au 30 octobre 2026", "[2]"), Assert.Single(paragraph.Notes!)));
    }

    [Theory]
    [InlineData("note-a", "")]
    [InlineData("note-a", "<div id='note-a'><p class='assnatFootnoteText'>(<a href='#ref-a'>[1]</a>)&nbsp;</p></div>")]
    [InlineData("note-a", "<div id='note-a'>Note</div><a name='note-a'>Autre cible</a>")]
    [InlineData("note-a", "<div id='note-a'><p class='assnatFootnoteText'>(<a href='#ref-a'>[1]</a>) Texte autorisé</p><p>Autre paragraphe</p></div>")]
    [InlineData("note-a", "<div id='note-a'><p class='assnatFootnoteText'>(<a href='#ref-b'>[1]</a>) Retour vers un autre paragraphe</p></div>")]
    [InlineData("note-a", "<div id='note-a'><p class='assnatFootnoteText'>(<a href='#ref-a'>[1]</a>) Retour ambigu</p></div><a name='ref-a'></a>")]
    [InlineData("note-b", "<div id='note-b'><p class='assnatFootnoteText'>(<a href='#ref-b'>[2]</a>) Note du paragraphe non approuvé</p></div>")]
    [InlineData("note-d", "<div id='note-d'><p class='assnatFootnoteText'>(<a href='#ref-d'>[4]</a>) Note de l’autre annexe</p></div>")]
    public async Task CaptureRejectsIncompleteFootnoteAuthorizations(string note, string targets)
    {
        var (connector, report, sha256) = ReportWithHearingNotes(targets);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("hearing", new HashSet<int> { 2 }, Notes: new HashSet<string> { note }),
                new("commission", new HashSet<int> { 1 })], CancellationToken.None);

        Assert.Empty(captured.Paragraphs);
    }

    private static (AssembleeHearingConnector Connector, AssembleeHearingReport Report, string Sha256) ReportWithHearingNotes(
        string targets)
    {
        var raw = Encoding.UTF8.GetBytes(ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">LISTE DES PERSONNES AUDITIONNÉES PAR LA RAPPORTEURE SPÉCIALE</a></p>
            <p><strong>Agence fictive</strong></p>
            <p>– M. Paul Martin, chef de la mission (<a id="ref-a"></a><a href="#note-a">[1]</a>) <a href="#note-c">[3]</a></p>
            <p>– Mme Sarah Laurent, directrice juridique (<a id="ref-b"></a><a href="#note-b">[2]</a>)</p>
            <p class="assnatAN1PARTIE"><a id="commission">LISTE DES PERSONNES AUDITIONNÉES</a></p>
            <p>M. Louis Brun, directeur <a id="ref-d" href="#note-d">[4]</a></p>
            """).Replace("</body>", $"{targets}</body>", StringComparison.Ordinal));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        var report = new AssembleeHearingReport("AVISANR5L17B0101", "Rapport fictif", new DateOnly(2024, 10, 16), null);
        return (connector, report, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(raw)));
    }

    [Fact]
    public async Task CaptureUsesDocumentOrderAndPreservesLocalCoordinatesAcrossApprovedAnnexes()
    {
        var (connector, report, sha256) = MultiAnnexReport();

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("commission", new HashSet<int> { 1, 2 }), new("rapporteurs", new HashSet<int> { 1, 3 })],
            CancellationToken.None);

        Assert.Equal(sha256, captured.Document.Sha256);
        Assert.Collection(captured.Paragraphs,
            paragraph => Assert.Equal(new AssembleeHearingParagraph(1,
                $"{report.Key}#rapporteurs / annexe 1 / paragraphe 1", "Agence fictive", "rapporteurs", 1), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(3,
                $"{report.Key}#rapporteurs / annexe 1 / paragraphe 3", "Mme Sarah Laurent, directrice juridique", "rapporteurs", 3), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(4,
                $"{report.Key}#commission / annexe 3 / paragraphe 1", "Fédération fictive", "commission", 1), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(5,
                $"{report.Key}#commission / annexe 3 / paragraphe 2", "M. Robin Renard, secrétaire", "commission", 2), paragraph));
    }

    [Fact]
    public async Task CaptureIncludesAnApprovedListHeadingImmediatelyBeforeItsParagraph()
    {
        var (connector, report, sha256) = ReportWithListHeadings();

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("commission", new HashSet<int> { 1, 3 }), new("rapporteurs", new HashSet<int> { 2 }, new HashSet<int> { 2 })],
            CancellationToken.None);

        Assert.Collection(captured.Paragraphs,
            paragraph => Assert.Equal(new AssembleeHearingParagraph(1,
                $"{report.Key}#rapporteurs / annexe 1 / liste 2", "Fédération professionnelle fictive", "rapporteurs", 2,
                IsList: true), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(2,
                $"{report.Key}#rapporteurs / annexe 1 / paragraphe 2", "Mme Sarah Laurent, directrice juridique", "rapporteurs", 2), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(3,
                $"{report.Key}#commission / annexe 2 / paragraphe 1", "Agence fictive", "commission", 1), paragraph),
            paragraph => Assert.Equal(new AssembleeHearingParagraph(4,
                $"{report.Key}#commission / annexe 2 / paragraphe 3", "M. Robin Renard, secrétaire", "commission", 3), paragraph));
        Assert.True(JsonSerializer.SerializeToElement(captured.Paragraphs[0]).GetProperty("IsList").GetBoolean());
        Assert.False(JsonSerializer.SerializeToElement(captured.Paragraphs[0]).TryGetProperty("IsListEntry", out _));

        var legacy = await connector.ReadForAnalysisAsync(report, sha256,
            [new("commission", new HashSet<int> { 1, 3 }), new("rapporteurs", new HashSet<int> { 2 }, new HashSet<int>())],
            CancellationToken.None);

        Assert.Equal([2, 3, 5], legacy.Paragraphs.Select(paragraph => paragraph.Number));
        Assert.Equal(captured.Paragraphs.Skip(1).Select(paragraph => paragraph.Locator),
            legacy.Paragraphs.Select(paragraph => paragraph.Locator));
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(2, 3)]
    [InlineData(3, 2)]
    public async Task CaptureRejectsTheEntireSelectionWhenAListIsComplexOrTheSelectionExceedsTheAnnex(
        int paragraph, int list)
    {
        var (connector, report, sha256) = ReportWithListHeadings();

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { paragraph }, new HashSet<int> { list }), new("commission", new HashSet<int> { 1 })],
            CancellationToken.None);

        Assert.Empty(captured.Paragraphs);
    }

    [Theory]
    [InlineData(1, "absent", 1, false)]
    [InlineData(1, "rapporteurs", 1, false)]
    [InlineData(1, "commission", 3, false)]
    [InlineData(4, "commission", 1, false)]
    [InlineData(1, "commission", 1, true)]
    public async Task CaptureRejectsTheEntireSelectionWhenAnApprovedAnnexIsMissingDuplicatedOrIncomplete(
        int firstParagraph, string secondAnchor, int secondParagraph, bool duplicateDocumentAnchor)
    {
        var (connector, report, sha256) = MultiAnnexReport(duplicateDocumentAnchor);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { firstParagraph }), new(secondAnchor, new HashSet<int> { secondParagraph })],
            CancellationToken.None);

        Assert.Empty(captured.Paragraphs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaptureStopsAtTheNextAnnexRegardlessOfHeadingStyle(bool styled)
    {
        var (connector, report, sha256) = MultiAnnexReport(styled: styled);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 5 })], CancellationToken.None);

        Assert.Empty(captured.Paragraphs);
    }

    [Fact]
    public async Task CaptureRejectsAnAmbiguousAnchorForASingleAnnex()
    {
        var (connector, report, sha256) = MultiAnnexReport(duplicateDocumentAnchor: true);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("commission", new HashSet<int> { 2 })], CancellationToken.None);

        Assert.Empty(captured.Paragraphs);
    }

    [Fact]
    public async Task CaptureStopsAtWrittenContributionsInsideAList()
    {
        var bytes = Encoding.UTF8.GetBytes(ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="rapporteurs">PERSONNES ENTENDUES PAR LES RAPPORTEURS</a></p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            <ul><li><p>Contributions écrites :</p></li></ul>
            <p>M. Louis Brun, directeur</p>
            """));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(bytes)), TimeProvider.System);
        var report = new AssembleeHearingReport("AVISANR5L17B0101", "Rapport fictif", new DateOnly(2024, 10, 16), null);
        var sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

        Assert.Single((await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 1 })], CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 1, 2 })], CancellationToken.None)).Paragraphs);
    }

    [Theory]
    [InlineData("Personnes entendues")]
    [InlineData("Personnes auditionnées par les rapporteurs spéciaux")]
    [InlineData("Annexe : liste des personnes auditionnées par le rapporteur pour avis")]
    [InlineData("Annexe : Liste des personnes auditionnées ou rencontrées par le rapporteur pour avis")]
    [InlineData("Annexe n° 2<br>Liste des personnes auditionnées<br>par la rapporteure pour avis")]
    [InlineData("Liste des personnes entendues")]
    public async Task CaptureIncludesOnlyApprovedEntriesFromAnAnchoredHearingList(string heading)
    {
        var (connector, report, sha256) = HearingTransferFixture($"""
            <p class="assnatAN1PARTIE"><a href="#rapporteurs">{heading}</a></p>
            <p class="assnatAN1PARTIE"><a id="bookmark"></a><a id="rapporteurs">{heading}</a></p>
            <p>M. Paul Martin, chef de la mission</p>
            <ul>
              <li><span>Personne non approuvée</span></li>
              <li><span>Fédération professionnelle fictive</span></li>
            </ul>
            <p>Mme Sarah Laurent, directrice juridique</p>
            <p>Contributions<br>écrites</p>
            <p>M. Louis Brun, directeur</p>
            """);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 2 }, new HashSet<int> { 2 })], CancellationToken.None);
        var locator = $"{report.Key}#rapporteurs / annexe 1";
        Assert.Equal(
            [
                new AssembleeHearingParagraph(1, $"{locator} / liste 2", "Fédération professionnelle fictive",
                    "rapporteurs", 2, IsList: true, IsListEntry: true),
                new AssembleeHearingParagraph(2, $"{locator} / paragraphe 2", "Mme Sarah Laurent, directrice juridique",
                    "rapporteurs", 2)
            ],
            captured.Paragraphs);

        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "bookmark", new HashSet<int> { 1 }, CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "rapporteurs", new HashSet<int> { 3 }, CancellationToken.None)).Paragraphs);
    }

    [Fact]
    public async Task NewTransferHeadingPreservesOriginalAnnexOrdinalsAndLegacyAffiliations()
    {
        var (connector, report, sha256) = HearingTransferFixture("""
            <p class="assnatAN1PARTIE"><a id="nouvelle">Personnes entendues</a></p>
            <p><strong>Agence fictive</strong></p>
            <p>M. Paul Martin, chef de la mission</p>
            <p class="assnatAN1PARTIE"><a id="existante">Liste des personnes auditionnées</a></p>
            <p><strong>Fédération professionnelle fictive</strong></p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            """);

        var original = await connector.ReadForAnalysisAsync(report, sha256,
            "existante", new HashSet<int> { 2 }, CancellationToken.None);
        var locator = $"{report.Key}#existante / annexe 1 / paragraphe 2";
        Assert.Equal(new AssembleeHearingParagraph(2, locator, "Mme Sarah Laurent, directrice juridique"),
            Assert.Single(original.Paragraphs));

        var combined = await connector.ReadForAnalysisAsync(report, sha256,
            [new("existante", new HashSet<int> { 2 }), new("nouvelle", new HashSet<int> { 2 })], CancellationToken.None);
        Assert.Equal([$"{report.Key}#nouvelle / annexe 2 / paragraphe 2", locator],
            combined.Paragraphs.Select(paragraph => paragraph.Locator));
        Assert.Equal("Sarah Laurent", Assert.Single(
            (await connector.ReadReportAsync(report.Key, report, CancellationToken.None)).Affiliations).RawName);
    }

    [Theory]
    [InlineData("""<p id="hearing">Liste des auditions et contributions écrites reçues par le rapporteur spécial</p>""")]
    [InlineData("""<p id="hearing">Annexe n° 1 : Liste des personnes entendues et des contributions écrites reçues</p>""")]
    [InlineData("""<div><p id="hearing">Personnes entendues</p><p>Mme Sarah Laurent, directrice juridique</p></div>""")]
    public async Task CaptureRequiresASeparateHearingHeadingInTheReportBody(string heading)
    {
        var (connector, report, sha256) = HearingTransferFixture($"""
            {heading}
            <p>Mme Sarah Laurent, directrice juridique</p>
            """);

        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "hearing", new HashSet<int> { 1 }, CancellationToken.None)).Paragraphs);
    }

    [Theory]
    [InlineData("", "Contribution écrite reçues :")]
    [InlineData("", "Liste des contribution écrite")]
    [InlineData("<p>(par ordre chronologique)</p><p><strong>Auditions</strong></p>", "Contributions<br>écrites")]
    public async Task CaptureUsesTheMixedTitleAnchorAndStopsBeforeWrittenContributions(string prelude, string boundary)
    {
        var (connector, report, sha256) = HearingTransferFixture($"""
            <p class="assnatAN1PARTIE"><a id="number">Annexe n° 1</a><br>
            <a id="hearing">Liste des personnes entendues et des contributions écrites reçues</a></p>
            {prelude}
            <p>M. Paul Martin, chef de la mission</p>
            <p>{boundary}</p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            """);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            "hearing", new HashSet<int> { 1 }, CancellationToken.None);
        Assert.Equal(new AssembleeHearingParagraph(1, $"{report.Key}#hearing / annexe 1 / paragraphe 1",
            "M. Paul Martin, chef de la mission"), Assert.Single(captured.Paragraphs));

        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "hearing", new HashSet<int> { 1, 2 }, CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "number", new HashSet<int> { 1 }, CancellationToken.None)).Paragraphs);
    }

    [Fact]
    public async Task MixedTitleWithWrittenOnlySubtitleDoesNotOpenCapture()
    {
        var (connector, report, sha256) = HearingTransferFixture("""
            <p class="assnatAN1PARTIE" id="hearing">Liste des auditions et contributions écrites<br>Contributions écrites</p>
            <p>M. Paul Martin, chef de la mission</p>
            <p>Contributions écrites reçues</p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            """);

        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "hearing", new HashSet<int> { 1 }, CancellationToken.None)).Paragraphs);
    }

    [Theory]
    [InlineData("Liste des auditions et contributions écrites", "<p>Contributions écrites</p>")]
    [InlineData("Liste des personnes auditionnées ou rencontrées par le rapporteur pour avis", "")]
    public async Task ExtendedTitlesKeepOrdinalsOfPreviouslyRecognizedTransferAnnexes(string heading, string boundary)
    {
        var (connector, report, sha256) = HearingTransferFixture($"""
            <p class="assnatAN1PARTIE" id="new">{heading}</p>
            <p>M. Paul Martin, chef de la mission</p>
            {boundary}
            <p class="assnatAN1PARTIE" id="existing">Personnes entendues</p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            """);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("new", new HashSet<int> { 1 }), new("existing", new HashSet<int> { 1 })], CancellationToken.None);
        Assert.Equal(
            [$"{report.Key}#new / annexe 2 / paragraphe 1", $"{report.Key}#existing / annexe 1 / paragraphe 1"],
            captured.Paragraphs.Select(paragraph => paragraph.Locator));
    }

    [Theory]
    [InlineData("\uF0D8 Contribution écrite :")]
    [InlineData("\uF0D8 Réponse à un questionnaire")]
    public async Task CaptureStopsAtBulletPrefixedWrittenMaterial(string boundary)
    {
        var (connector, report, sha256) = HearingTransferFixture($"""
            <p class="assnatAN2GRANDIsansnum"><a id="rapporteurs">Annexe<br>Liste des personnes entendues par le rapporteur pour avis</a></p>
            <p>M. Paul Martin, chef de la mission</p>
            <p>{boundary}</p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            """);

        Assert.Single((await connector.ReadForAnalysisAsync(report, sha256,
            "rapporteurs", new HashSet<int> { 1 }, CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "rapporteurs", new HashSet<int> { 1, 3 }, CancellationToken.None)).Paragraphs);
    }

    [Theory]
    [InlineData("""<p style="text-align:center"><span style="font-weight:bold">DÉPLACEMENT</span></p>""")]
    [InlineData("""<p style="text-align:center"><strong>CHAPITRE II</strong></p>""")]
    [InlineData("""<p style="text-align:center">Chapitre I<sup>er</sup><br><strong>Accès aux soins</strong></p>""")]
    public async Task CaptureStopsAtAnUnanchoredTravelOrChapterHeading(string boundary)
    {
        var (connector, report, sha256) = HearingTransferFixture($"""
            <p class="assnatAN1PARTIE"><a id="rapporteurs">Personnes entendues</a></p>
            <p><strong>Déplacement à Tunis (mars 2024)</strong></p>
            <p>M. Paul Martin, chef de la mission</p>
            <ul><li>Fédération professionnelle fictive</li></ul>
            {boundary}
            <p>Mme Sarah Laurent, directrice juridique</p>
            <ul><li>Organisation extérieure</li></ul>
            """);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 1, 2 }, new HashSet<int> { 1 })], CancellationToken.None);
        Assert.Equal(3, captured.Paragraphs.Length);
        Assert.Equal("Déplacement à Tunis (mars 2024)", captured.Paragraphs[0].Text);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 2, 4 }, new HashSet<int> { 1 })], CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 2 }, new HashSet<int> { 1, 2 })], CancellationToken.None)).Paragraphs);
    }

    [Fact]
    public async Task CaptureNumberedAppendixKeepsParagraphAndListOrdinalsAcrossLayoutBreaks()
    {
        var (connector, report, sha256) = NumberedHearingAppendix("""
            <p>Agence fictive</p>
            <ul>
              <li><span>Personne non approuvée</span></li>
              <li><span>Mme Sarah Laurent, directrice juridique</span></li>
            </ul>
            <p class="assnatlisteavectirets"><a id="_Hlk123"></a><a id="_Hlk124">M. Paul Martin, chef de la mission</a></p>
            <br style="clear:both; mso-column-break-before:always" />
            <ul><li><strong>Fédération fictive</strong></li></ul>
            <p class="assnatListParagraph"><a id="_Hlk125">M. Louis Brun, directeur</a></p>
            """);

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 1, 3 }, new HashSet<int> { 2, 3 })], CancellationToken.None);
        var locator = $"{report.Key}#rapporteurs / annexe 1";
        Assert.Equal(
            [
                new AssembleeHearingParagraph(1, $"{locator} / paragraphe 1", "Agence fictive", "rapporteurs", 1),
                new AssembleeHearingParagraph(2, $"{locator} / liste 2", "Mme Sarah Laurent, directrice juridique",
                    "rapporteurs", 2, IsList: true, IsListEntry: true),
                new AssembleeHearingParagraph(3, $"{locator} / liste 3", "Fédération fictive",
                    "rapporteurs", 3, IsList: true, IsListEntry: true),
                new AssembleeHearingParagraph(4, $"{locator} / paragraphe 3", "M. Louis Brun, directeur", "rapporteurs", 3)
            ],
            captured.Paragraphs);
        Assert.True(JsonSerializer.SerializeToElement(captured.Paragraphs[1]).GetProperty("IsListEntry").GetBoolean());
        Assert.False(JsonSerializer.SerializeToElement(captured.Paragraphs[3]).TryGetProperty("IsListEntry", out _));

        var paragraphsOnly = await connector.ReadForAnalysisAsync(report, sha256,
            "rapporteurs", new HashSet<int> { 2, 3 }, CancellationToken.None);
        Assert.Equal([2, 3], paragraphsOnly.Paragraphs.Select(paragraph => paragraph.Number));
        Assert.All(paragraphsOnly.Paragraphs, paragraph => Assert.False(paragraph.IsList));
        Assert.Equal($"{locator} / paragraphe 2", paragraphsOnly.Paragraphs[0].Locator);
        Assert.Equal("M. Paul Martin, chef de la mission", paragraphsOnly.Paragraphs[0].Text);

        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 1 }, new HashSet<int> { 4 })], CancellationToken.None)).Paragraphs);
    }

    [Fact]
    public async Task CaptureContinuesThroughAnInlineWordBookmarkInAnUnnumberedAppendix()
    {
        var raw = Encoding.UTF8.GetBytes(ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="rapporteurs">LISTE DES PERSONNES AUDITIONNÉES</a></p>
            <p><strong>Agence fictive</strong></p>
            <p><a id="_Hlk124">M. Paul Martin, chef de la mission</a></p>
            """));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        var report = new AssembleeHearingReport("AVISANR5L17B0101", "Rapport fictif", new DateOnly(2024, 10, 16), null);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(raw));

        var captured = await connector.ReadForAnalysisAsync(report, sha256,
            "rapporteurs", new HashSet<int> { 2 }, CancellationToken.None);
        Assert.Equal("M. Paul Martin, chef de la mission", Assert.Single(captured.Paragraphs).Text);
        Assert.Empty((await connector.ReadReportAsync(report.Key, report, CancellationToken.None)).Affiliations);
    }

    [Theory]
    [InlineData("<ul><li>Contributions écrites :</li><li>Organisation extérieure</li></ul>")]
    [InlineData("<ul><li><ul><li>Sous-liste extérieure</li></ul></li></ul>")]
    [InlineData("<ul><li><div>Bloc extérieur</div></li></ul>")]
    [InlineData("<ul><li id='_Toc126'>Rubrique suivante</li></ul>")]
    [InlineData("<p class='assnatListParagraph'><a id='_Hlk124'>Texte</a><a id='_Toc125'>Rubrique suivante</a></p>")]
    [InlineData("<p class='assnatListParagraph' id='_Hlk124'>Rubrique suivante</p>")]
    [InlineData("<p class='assnatANTitre2 assnatListParagraph'><a id='_Hlk124'>Rubrique suivante</a></p>")]
    [InlineData("<p><a id='_Hlk124'>Contributions<br>écrites</a></p>")]
    [InlineData("<p><a id='_Hlk124'>Liste des personnes auditionnées par le<br>rapporteur spécial</a></p>")]
    [InlineData("<p>Annexe n° 3 : Documents</p>")]
    [InlineData("<hr>")]
    [InlineData("<br>")]
    public async Task CaptureNumberedAppendixStopsAtStructuralBoundaries(string boundary)
    {
        var (connector, report, sha256) = NumberedHearingAppendix($"""
            <p>Agence fictive</p>
            {boundary}
            <p>M. Paul Martin, chef de la mission</p>
            <ul><li>Fédération extérieure</li></ul>
            """);

        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            "rapporteurs", new HashSet<int> { 1, 2 }, CancellationToken.None)).Paragraphs);
        Assert.Empty((await connector.ReadForAnalysisAsync(report, sha256,
            [new("rapporteurs", new HashSet<int> { 1 }, new HashSet<int> { 1 })], CancellationToken.None)).Paragraphs);
    }

    private static (AssembleeHearingConnector Connector, AssembleeHearingReport Report, string Sha256) NumberedHearingAppendix(
        string body) => HearingTransferFixture($"""
            <p class="assnatAN1PARTIE"><a id="rapporteurs">Annexe n° 2 : Liste des personnes auditionnées</a></p>
            {body}
            """);

    private static (AssembleeHearingConnector Connector, AssembleeHearingReport Report, string Sha256) HearingTransferFixture(
        string body)
    {
        var raw = Encoding.UTF8.GetBytes(ReportHtml(body));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        var report = new AssembleeHearingReport("AVISANR5L17B0101", "Rapport fictif", new DateOnly(2024, 10, 16), null);
        return (connector, report, Convert.ToHexStringLower(SHA256.HashData(raw)));
    }

    private static (AssembleeHearingConnector Connector, AssembleeHearingReport Report, string Sha256) MultiAnnexReport(
        bool duplicateDocumentAnchor = false, bool styled = true)
    {
        var duplicate = duplicateDocumentAnchor ? "<p id=commission>Rappel des travaux</p>" : "";
        var omittedTitle = styled ? "<strong>LISTE DES PERSONNES AUDITIONNÉES</strong>" : "LISTE DES PERSONNES AUDITIONNÉES";
        var html = ReportHtml($"""
            {duplicate}
            <p><a name="rapporteurs"><strong>LISTE DES PERSONNES AUDITIONNÉES</strong></a></p>
            <p><strong>Agence fictive</strong></p>
            <p>M. Paul Martin, chef de la mission</p>
            <p>Mme Sarah Laurent, directrice juridique</p>
            <p id="omitted">{omittedTitle}</p>
            <p>Société omise</p>
            <p id="commission"><strong>LISTE DES PERSONNES AUDITIONNÉES</strong></p>
            <p><strong>Fédération fictive</strong></p>
            <p>M. Robin Renard, secrétaire</p>
            <p>Contributions écrites :</p>
            <p>M. Louis Brun, directeur</p>
            """);
        var raw = Encoding.UTF8.GetBytes(html);
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        var report = new AssembleeHearingReport("AVISANR5L17B0101", "Rapport fictif", new DateOnly(2024, 10, 16), null);
        return (connector, report, Convert.ToHexStringLower(SHA256.HashData(raw)));
    }

    private static (AssembleeHearingConnector Connector, AssembleeHearingReport Report, string Sha256) ReportWithListHeadings()
    {
        var raw = Encoding.UTF8.GetBytes(ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="rapporteurs">PERSONNES ENTENDUES PAR LES RAPPORTEURS</a></p>
            <ul><li>Groupe fictif Alpha</li><li>Groupe fictif Bêta</li></ul>
            <p>M. Paul Martin, chef de la mission</p>
            <ul><li><strong>Fédération&nbsp; professionnelle fictive</strong></li></ul>
            <p>Mme Sarah Laurent, directrice juridique</p>
            <ul><li><p>Contributions écrites :</p></li></ul>
            <ul><li>Organisation extérieure</li></ul>
            <p>M. Louis Brun, directeur</p>
            <h2 id="commission">PERSONNES ENTENDUES PAR LA COMMISSION SPÉCIALE</h2>
            <p>Agence fictive</p>
            <p>Mme Marie Laurent, directrice</p>
            <p>M. Robin Renard, secrétaire</p>
            """));
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => HtmlContent(raw)), TimeProvider.System);
        var report = new AssembleeHearingReport("AVISANR5L17B0101", "Rapport fictif", new DateOnly(2024, 10, 16), null);
        return (connector, report, Convert.ToHexStringLower(SHA256.HashData(raw)));
    }

    [Theory]
    [InlineData("matching-annex")]
    [InlineData("matching-single-line-title")]
    [InlineData("wrong-subject")]
    [InlineData("wrong-subtitle")]
    [InlineData("wrong-single-line-subtitle")]
    [InlineData("wrong-parent")]
    [InlineData("repeated-annex")]
    [InlineData("printed-wrong-tome")]
    public async Task BudgetAnnexOmittingItsTomeRequiresAnUnambiguousCatalogueAndMatchingCover(string scenario)
    {
        const string root = "RAPPANR5L17B0101";
        const string key = root + "-tIII-a7";
        const string deposit = "2024-10-16T00:00:00.000+02:00";
        const string publication = "2024-11-04T20:00:00.000+01:00";
        const string subject = "Politique fictive : orientations générales";
        var annex = Document(key, "RAPP", deposit, publication, title: subject);
        var divisions = new List<object>
        {
            scenario == "wrong-parent" ? annex : Document(root + "-tIII", "RAPP", deposit, null, annex)
        };
        if (scenario == "repeated-annex")
            divisions.Add(Document(root + "-tII", "RAPP", deposit, null,
                Document(root + "-tII-a07", "RAPP", deposit, "2024-10-18T20:00:00.000+02:00", title: subject)));
        var archive = Archive((root, Document(root, "RAPP", deposit, null, divisions)));
        var caption = scenario == "wrong-subject" ? "Autre politique" : "POLITIQUE FICTIVE :";
        var subtitle = scenario is "wrong-subtitle" or "wrong-single-line-subtitle" ? "Autre orientation" : "Orientations générales";
        var titleHtml = scenario is "matching-single-line-title" or "wrong-single-line-subtitle"
            ? $"<p>{caption} {subtitle}</p><p>Rapporteur spécial : M. Paul Martin</p>"
            : $"<p>{caption}</p><p>{subtitle}</p>";
        var tome = scenario == "printed-wrong-tome" ? "<p>TOME II</p>" : "";
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">LISTE DES PERSONNES AUDITIONNÉESPAR LE RAPPORTEUR SPÉCIAL</a></p>
            <p><strong>Agence fictive</strong></p>
            <p>– Alice Martin, directrice juridique.</p>
            <p>– Alice Martin, observations sur le texte.</p>
            <p>– Mme Alice Martin, excusée.</p>
            <p><a id="bookmark"></a>– M. Paul Martin, chef de la mission ;</p>
            <p><a id="bullet">–&nbsp;</a>M. Marc Vincent, secrétaire général.</p>
            <p>– Madame Alice, directrice juridique.</p>
            <p><strong>Mercredi 27 novembre 2024</strong></p>
            <p>– Mme Marie Gérard, présidente.</p>
            <p>Contributions écrites :</p>
            <p><strong>Société extérieure</strong></p>
            <p>– Mme Marie Gérard, présidente.</p>
            """, kind: "RAPPORT", division: $"{tome}<p>ANNEXE N° 7</p>{titleHtml}");
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(request =>
            request.RequestUri == AssembleeHearingConnector.CatalogueUrl
                ? new ByteArrayContent(archive) : HtmlContent(Encoding.UTF8.GetBytes(html))), TimeProvider.System);
        var day = new DateOnly(2024, 11, 4);
        var report = Assert.Single((await connector.ReadPublishedCatalogueAsync(day, day, CancellationToken.None)).Reports);

        if (scenario is "matching-annex" or "matching-single-line-title")
        {
            var result = await connector.ReadReportAsync(key, report, CancellationToken.None);
            Assert.Collection(result.Affiliations,
                affiliation => Assert.Equal(new AssembleeHearingAffiliation("Agence fictive", "Alice Martin", "directrice juridique.",
                    $"{key}#hearing / annexe 1 / paragraphe 2", "– Alice Martin, directrice juridique."), affiliation),
                affiliation => Assert.Equal("Paul Martin", affiliation.RawName),
                affiliation => Assert.Equal("Marc Vincent", affiliation.RawName));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadReportAsync(key, report, CancellationToken.None));
        }
    }

    [Theory]
    [InlineData("Avances à l’audiovisuel public", "Rapporteur spécial", true)]
    [InlineData("Avances à l’audiovisuel public", "Rapporteure spéciale", true)]
    [InlineData("Avances aux médias", "Rapporteur spécial", false)]
    [InlineData(null, "Rapporteur spécial", false)]
    [InlineData("Avances à l’audiovisuel public</p><p>Autre sujet", "Rapporteur spécial", false)]
    public async Task BudgetAnnexMatchesAllCatalogueSubjectsAndReadsAnExplicitSameGroup(
        string? finalSubject, string rapporteur, bool matching)
    {
        const string root = "RAPPANR5L17B0468";
        const string key = root + "-tIII-a31";
        const string deposit = "2024-10-19T00:00:00.000+02:00";
        const string publication = "2025-01-17T15:30:00.000+01:00";
        const string title = "Médias, livre et industries culturelles ; Audiovisuel public ; Avances à l'audiovisuel public";
        var annex = Document(key, "RAPP", deposit, publication, title: title);
        var archive = Archive((root, Document(root, "RAPP", deposit, null,
            Document(root + "-tIII", "RAPP", deposit, null, annex))));
        var cover = $"""
            <p>ANNEXE N° 31<br>&nbsp;</p>
            <p>Médias, livre et industries culturelles</p><p>&nbsp;</p>
            <p>AUDIOVISUEL PUBLIC</p>
            <p>{finalSubject}</p>
            <p>{rapporteur} : Denis Masséglia</p>
            """;
        var html = ReportHtml("""
            <p class="assnatAN1PARTIE"><a id="hearing">LISTE DES PERSONNES AUDITIONNÉES PAR LE RAPPORTEUR SPÉCIAL</a></p>
            <p><strong>TF1 :</strong></p>
            <p>– M. Maxime Cermack, responsable des affaires publiques du groupe TF1.</p>
            <p>– Mme Claire Martin, directrice juridique du groupe M6.</p>
            <p>– Mme Alice Mercier, directrice juridique du groupe TF1 Studio.</p>
            <p>– M. Louis Legrand, directeur chez Société extérieure du groupe TF1.</p>
            <p><strong>Groupe M6 :</strong></p>
            <p>– Mme Claire Martin, directrice juridique du groupe M6.</p>
            <p>– Mme Agathe Morel, responsable juridique du groupe TF1.</p>
            """, number: 468, kind: "RAPPORT", date: "19 octobre 2024", division: cover);
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(request =>
            request.RequestUri == AssembleeHearingConnector.CatalogueUrl
                ? new ByteArrayContent(archive) : HtmlContent(Encoding.UTF8.GetBytes(html))), TimeProvider.System);
        var date = new DateOnly(2025, 1, 17);
        var report = Assert.Single((await connector.ReadPublishedCatalogueAsync(date, date, CancellationToken.None)).Reports);

        if (!matching)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => connector.ReadReportAsync(key, report, CancellationToken.None));
            return;
        }

        var affiliations = (await connector.ReadReportAsync(key, report, CancellationToken.None)).Affiliations;

        Assert.Collection(affiliations,
            affiliation => Assert.Equal(new AssembleeHearingAffiliation("TF1", "Maxime Cermack", "responsable des affaires publiques",
                $"{key}#hearing / annexe 1 / paragraphe 2",
                "– M. Maxime Cermack, responsable des affaires publiques du groupe TF1."), affiliation),
            affiliation => Assert.Equal(new AssembleeHearingAffiliation("Groupe M6", "Claire Martin", "directrice juridique",
                $"{key}#hearing / annexe 1 / paragraphe 7",
                "– Mme Claire Martin, directrice juridique du groupe M6."), affiliation));
    }

    [Theory]
    [InlineData("html-fallback")]
    [InlineData("binary-pdf")]
    [InlineData("truncated")]
    [InlineData("wrong-report")]
    [InlineData("wrong-date")]
    [InlineData("sibling-tome")]
    [InlineData("sibling-annex")]
    public async Task Report_RejectsInvalidHttp200InsteadOfReturningAnEmptyReport(string failure)
    {
        var body = "<p>La commission a examiné le projet de loi.</p>";
        var content = failure switch
        {
            "html-fallback" => HtmlContent(Encoding.UTF8.GetBytes("""
                <!DOCTYPE html><html lang="fr-FR"><body>
                <h1>Assemblée nationale</h1><p>Le document N° 101 est momentanément indisponible.</p>
                </body></html>
                """)),
            "binary-pdf" => new ByteArrayContent("%PDF-1.6"u8.ToArray())
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/pdf") }
            },
            "truncated" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body)[..^14])),
            "wrong-date" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, date: "17 octobre 2024"))),
            "sibling-tome" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, division: "<p>TOME II</p>"))),
            "sibling-annex" => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, division: "<p>TOME III</p><p>ANNEXE N° 8</p>"))),
            _ => HtmlContent(Encoding.UTF8.GetBytes(ReportHtml(body, number: 102)))
        };
        var connector = new AssembleeHearingConnector(new FixtureHttpHandler(_ => content), TimeProvider.System);
        var key = failure switch
        {
            "sibling-tome" => "AVISANR5L17B0101-tI",
            "sibling-annex" => "AVISANR5L17B0101-tIII-a7",
            _ => "AVISANR5L17B0101"
        };
        var observed = new AssembleeHearingReport(key, "Avis fictif", new DateOnly(2024, 10, 16), null);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => connector.ReadReportAsync(key, observed, CancellationToken.None));
    }

    private static string ReportHtml(string body, int number = 101, string kind = "AVIS",
        string date = "16 octobre 2024", string division = "", bool laterBody = false) => $"""
        <!DOCTYPE html><html lang="fr-FR"><head><meta charset="utf-8"></head><body>
        <div class="assnatSection1">
            <p>N°&nbsp;<span>{number}</span></p>
            <p>ASSEMBLÉE NATIONALE</p>
            <p>DIX-SEPTIÈME LÉGISLATURE</p>
            <p>Enregistré à la Présidence de l’Assemblée nationale<br>le {date}</p>
            <p>{kind}</p>
            {division}
        </div>
        {(laterBody ? "<div class=assnatSection2><p>&nbsp;</p></div>" : "")}
        <div class="assnatSection{(laterBody ? 3 : 2)}">{body}</div>
        </body></html>
        """;

    private static ByteArrayContent HtmlContent(byte[] bytes) => new(bytes)
    {
        Headers = { ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "utf-8" } }
    };

    private static object Document(string uid, string? type, string deposit, string? publication, object? division = null,
        string? title = null) =>
        new
        {
            uid,
            classification = type is null ? null : new { type = new { code = type } },
            titres = new { titrePrincipal = title ?? $"Rapport {uid}" },
            cycleDeVie = new
            {
                chrono = new
                {
                    dateDepot = deposit,
                    datePublicationWeb = publication,
                    datePublication = "2024-11-12T00:00:00.000+01:00"
                }
            },
            divisions = new { division }
        };

    private static byte[] Archive(params (string Key, object Document)[] documents)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (key, document) in documents)
            {
                using var entry = zip.CreateEntry($"json/document/{key}.json").Open();
                JsonSerializer.Serialize(entry, new { document });
            }
        }

        return buffer.ToArray();
    }

    private sealed class FixtureHttpHandler(Func<HttpRequestMessage, HttpContent> reply)
        : HttpMessageHandler, IHttpClientFactory
    {
        public int Requests { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = reply(request),
                RequestMessage = request
            });
        }
    }
}
