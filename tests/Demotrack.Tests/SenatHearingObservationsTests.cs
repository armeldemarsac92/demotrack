using System.Net;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatHearingObservationsTests
{
    private const string Selector = "/rap/l25-520/l25-5207.html";
    private const string CoverUrl = "https://www.senat.fr/rap/l25-520/l25-520.html";
    private const string AppendixUrl = "https://www.senat.fr" + Selector;
    private const string CatalogueUrl = "https://www.senat.fr/rapports/derniers-rapports.html";
    private const string NoticePath = "/notice-rapport/2025/l25-520-notice.html";
    private const string NoticeUrl = "https://www.senat.fr" + NoticePath;
    private const string Heading = "LISTE DES PERSONNES ENTENDUES";
    private const string Standalone = """
        <p><strong>Agence des conventions (ADC)</strong></p>
        <p>-&nbsp;Mme&nbsp;Sarah D’ARCI, cheffe du bureau des conventions&nbsp;;</p>
        <p>- Mme Alice MARTIN, directrice générale de 2010 à 2018.</p>
        <p>- M. Julien MOREL, directeur de Société Tiers.</p>
        <p><strong>Table ronde des établissements</strong></p>
        <p>- Mme Alice ROBERT, présidente.</p>
        <h2>Autre section</h2>
        <p><strong>Groupe fictif</strong></p><p>- M. Marc DUPONT, directeur.</p>
        """;

    [Fact]
    public async Task MapsTheDateAndExactWitnessFromTheAnnexNamedInTheOfficialContents()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone), TimeProvider.System);

        var snapshot = await source.ReadAsync(Selector, CancellationToken.None);

        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        var position = Assert.Single(snapshot.Observations.OfType<PositionObservation>());
        var date = new DateOnly(2026, 3, 5);
        Assert.Equal("Sarah D’ARCI", person.FamilyName);
        Assert.Equal("Agence des conventions (ADC)", organization.DisplayName);
        Assert.Equal("cheffe du bureau des conventions", position.Title);
        Assert.Equal("l25-520:hearings", snapshot.PublicationScope);
        Assert.Equal([AppendixUrl, CoverUrl], Assert.IsType<string[]>(snapshot.DocumentWithdrawalAliases));
        Assert.True(snapshot.TrackDocumentCorrections);
        Assert.Equal("rules:3:2026-03-05", snapshot.Document.Version);
        Assert.Null(snapshot.Document.PublishedOn);
        Assert.Equal(date, position.Evidence.ObservedOn);
        Assert.Null(position.SourcePublishedOn);
        Assert.Null(position.AffiliationHearingOn);
        Assert.Equal(AffiliationIdentityRole.Mention, position.AffiliationIdentityRole);
        Assert.Equal("unknown", position.TemporalStatus);
        Assert.Null(position.EffectiveFrom);
        Assert.Null(position.EffectiveTo);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 2", position.Evidence.Locator);
        Assert.All(snapshot.Observations, observation =>
        {
            Assert.True(observation.Evidence.IsPublic);
            Assert.Equal([new ObservationWithdrawalKey("document", AppendixUrl), new("document", CoverUrl)],
                Assert.IsType<ObservationWithdrawalKey[]>(observation.Evidence.WithdrawalKeys));
        });
    }

    [Fact]
    public async Task MapsStructuredInlineWitnessesThroughTheStartOfWrittenContributions()
    {
        const string heading = Heading + "<br>ET DES CONTRIBUTIONS ÉCRITES";
        const string body = """
            <p class="sh_center">PERSONNES ENTENDUES</p>
            <p><u>Mardi 17 février 2026</u></p>
            <p><em>- Agence des conventions (ADC)&nbsp;: </em><strong>MM. Paul LENOIR</strong>,
            directeur général, <strong>Hugo MAILLET</strong>, responsable des affaires publiques, et
            <strong>Mme Anne MARTIN</strong>, juriste en droit de l'environnement.</p>
            <p><em>- Audition commune de plusieurs organismes&nbsp;: </em><strong>Mme Alice ROBERT</strong>, présidente.</p>
            <p class="sh_center">-<br>Contribution écrite -</p>
            <p><em>- Fédération des conventions&nbsp;: </em><strong>M. Max MARTIN</strong>, directeur général.</p>
            """;
        var source = new SenatHearingObservations(new Pages(heading, body), TimeProvider.System);

        var snapshot = await source.ReadAsync(Selector, CancellationToken.None);

        Assert.Equal(3, snapshot.Received);
        Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        Assert.Equal(["Paul LENOIR", "Hugo MAILLET", "Anne MARTIN"],
            snapshot.Observations.OfType<PersonObservation>().Select(person => person.FamilyName));
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(["directeur général", "responsable des affaires publiques", "juriste en droit de l'environnement"],
            positions.Select(position => position.Title));
        Assert.Equal(["professional_affiliation", "institutional_relations", "professional_affiliation"],
            positions.Select(position => position.PositionKind));
        Assert.All(positions, position =>
        {
            Assert.Equal(new DateOnly(2026, 2, 17), position.AffiliationHearingOn);
            Assert.Equal(new DateOnly(2026, 3, 5), position.Evidence.ObservedOn);
            Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 3 / audition du 2026-02-17",
                position.Evidence.Locator);
        });
    }

    [Fact]
    public async Task RepeatedAffiliationUsesTheLatestExplicitHearingWithItsOwnLocator()
    {
        const string witness = """
            <p><strong>Agence des conventions (ADC)</strong></p>
            <p>- Mme Sarah D’ARCI, responsable des affaires publiques.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, witness +
            "<p><u>5 mars 2026</u></p>" + witness + "<p><u>17 février 2026</u></p>" + witness), TimeProvider.System);
        var undated = new SenatHearingObservations(new Pages(Heading, witness), TimeProvider.System);

        var position = Assert.Single((await source.ReadAsync(Selector, CancellationToken.None)).Observations.OfType<PositionObservation>());
        var original = Assert.Single((await undated.ReadAsync(Selector, CancellationToken.None)).Observations.OfType<PositionObservation>());

        Assert.Equal(original.Evidence.ExternalId, position.Evidence.ExternalId);
        Assert.Equal(new DateOnly(2026, 3, 5), position.AffiliationHearingOn);
        Assert.Equal($"{AppendixUrl}#toc11 / dépôt du 2026-03-05 / paragraphe 5 / audition du 2026-03-05",
            position.Evidence.Locator);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sh_center")]
    public async Task MapsEachDateGroupAndKeepsTheAffiliationKeyWhenItsDateChanges(string hearingClass)
    {
        var firstBlock = $"""
            <p><u>Mardi 17 février 2026</u></p>
            <p class="{hearingClass}"><u>Audition</u></p>
            <p><strong>Agence des conventions (ADC)</strong></p>
            <p><strong>- Mme. Sarah D’ARCI</strong>, responsable des relations institutionnelles.</p>
            """;
        const string secondBlock = """
            <p class="sh_justify"><u>5 mars 2026</u></p>
            <p><strong>Fédération des conventions</strong></p>
            <p>- M. Max MARTIN, responsable des affaires publiques locales.</p>
            """;
        var source = new SenatHearingObservations(new Pages(Heading, firstBlock + secondBlock), TimeProvider.System);
        var corrected = new SenatHearingObservations(new Pages(Heading,
            firstBlock.Replace("Mardi 17", "Mercredi 18", StringComparison.Ordinal)), TimeProvider.System);

        var snapshot = await source.ReadAsync(Selector, CancellationToken.None);
        var correctedSnapshot = await corrected.ReadAsync(Selector, CancellationToken.None);

        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal([new DateOnly(2026, 2, 17), new DateOnly(2026, 3, 5)],
            positions.Select(position => position.AffiliationHearingOn));
        Assert.All(positions, position => Assert.Equal("institutional_relations", position.PositionKind));
        var correctedPosition = Assert.Single(correctedSnapshot.Observations.OfType<PositionObservation>());
        Assert.Equal(new DateOnly(2026, 2, 18), correctedPosition.AffiliationHearingOn);
        Assert.Equal(positions[0].Evidence.ExternalId, correctedPosition.Evidence.ExternalId);
    }

    [Theory]
    [InlineData("<p><u>Mardi 30 février 2026</u></p>")]
    [InlineData("<p><u>Mardi 18 février 2026</u></p>")]
    [InlineData("<p><u>Février 2026</u></p>")]
    [InlineData("<p><em>10 janvier 2026</em></p>")]
    [InlineData("<p><u>Mardi 10 mars 2026</u></p>")]
    [InlineData("<p><strong>Table ronde des établissements</strong></p>")]
    [InlineData("<p class=\"sh_center\">PERSONNES ENTENDUES</p>")]
    public async Task DoesNotCarryAnEarlierDateAcrossAnInvalidMarkerOrSection(string followingMarker)
    {
        var source = new SenatHearingObservations(new Pages(Heading, $"""
            <p><u>Mardi 17 février 2026</u></p>
            <p><em>- Agence des conventions (ADC) : </em><strong>Mme Sarah D’ARCI</strong>, présidente.</p>
            {followingMarker}
            <p><em>- Fédération des conventions : </em><strong>M. Max MARTIN</strong>, directeur des affaires réglementaires.</p>
            """), TimeProvider.System);

        var snapshot = await source.ReadAsync(Selector, CancellationToken.None);

        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(new DateOnly(2026, 2, 17), positions[0].AffiliationHearingOn);
        Assert.Null(positions[1].AffiliationHearingOn);
        Assert.Equal("professional_affiliation", positions[1].PositionKind);
        Assert.DoesNotContain("audition du", positions[1].Evidence.Locator);
    }

    [Theory]
    [InlineData("l25-5208.html#toc11", "2026-03-05")]
    [InlineData("l25-5207.html#toc11", "2026-03-06")]
    public async Task RejectsMismatchWithTheContentsOrTheDatePrintedByTheSenate(string link, string appendixDate)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, link, appendixDate), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(Selector, CancellationToken.None));
    }

    [Theory]
    [InlineData("https://www.senat.fr/rap/l25-520/l25-5207.html")]
    [InlineData("/rap/l25-520/l25-5217.html")]
    [InlineData("/rap/l25-520/l25-520_mono.html")]
    [InlineData("/rap/l25-520/l25-5207.html#toc11")]
    public void SelectorRequiresOneNativeAppendixPath(string selector) =>
        Assert.False(SenatHearingObservations.IsSupportedSelector(selector));

    [Theory]
    [InlineData(CoverUrl)]
    [InlineData(NoticePath)]
    public async Task DiscoversTheSameScopedSnapshotThroughTheRecentReportCatalogue(string link)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, catalogueLink: link), TimeProvider.System);

        var catalogue = await source.ReadRecentReportsAsync(CancellationToken.None);
        var report = Assert.Single(catalogue.Reports);
        Assert.Empty(catalogue.InvalidRows);
        var snapshot = Assert.IsType<ObservationSnapshot>((await source.ReadRecentReportAsync(report, CancellationToken.None)).Snapshot);
        var selected = await source.ReadAsync(Selector, CancellationToken.None);

        Assert.Equal(selected.PublicationScope, snapshot.PublicationScope);
        Assert.Equal(selected.DocumentWithdrawalAliases, snapshot.DocumentWithdrawalAliases);
        Assert.Equal(selected.Observations.Select(item => item.Evidence.ExternalId),
            snapshot.Observations.Select(item => item.Evidence.ExternalId));
        Assert.True(snapshot.TrackDocumentCorrections);
    }

    [Theory]
    [InlineData("CONCLUSION", Standalone, true)]
    [InlineData(Heading, "<p>Néant.</p>", true)]
    [InlineData(Heading, "<p>Contributions sans affiliations nominatives</p>", false)]
    [InlineData("LISTE DES PERSONNES AUDITIONNÉES", Standalone, false)]
    public async Task DistinguishesACompleteEmptyCorrectionFromAnUnreadableAnnex(string heading, string body, bool verified)
    {
        var source = new SenatHearingObservations(new Pages(heading, body), TimeProvider.System);

        var edition = await source.ReadRecentReportAsync(new Uri(CoverUrl), CancellationToken.None);
        Assert.Equal("l25-520:hearings", edition.Scope);
        if (verified)
        {
            var snapshot = Assert.IsType<ObservationSnapshot>(edition.Snapshot);
            Assert.Empty(snapshot.Observations);
            Assert.Contains(CoverUrl, snapshot.DocumentWithdrawalAliases!);
        }
        else
            Assert.Null(edition.Snapshot);
    }

    [Theory]
    [InlineData("Au nom de la commission mixte paritaire (1)", true)]
    [InlineData("Au nom de la commission mixte paritaire(1)", true)]
    [InlineData("Rapport sur les conventions", false)]
    public async Task RecognizesTheUnpaginatedConferenceReportAndRejectsAnOrdinaryMissingToc(string title, bool conference)
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, coverContents: $"""
            <nav class="page-pagination"><div class="dropdown-menu">
            <a class="dropdown-item" href="l25-5201.pdf">PDF</a></div></nav>
            <p><sup>{title}</sup></p>
            </section><section class="section"><p>Thèmes associés</p>
            """), TimeProvider.System);

        if (conference)
            Assert.Null((await source.ReadRecentReportAsync(new Uri(CoverUrl), CancellationToken.None)).Snapshot);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadRecentReportAsync(new Uri(CoverUrl), CancellationToken.None));
    }

    [Fact]
    public async Task ReadsValidCatalogueRowsEvenWhenTheLabelChangesAndAnotherRowIsInvalid()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone, catalogueLabel: "Consulter le texte",
            additionalCatalogueRow: """
                <li class="list-group-item"><h2 class="list-group-title">Second rapport</h2>
                <a href="https://www.senat.fr.example.org/rap/l25-521/l25-521.html">Rapport n° 521</a></li>
                """), TimeProvider.System);

        var catalogue = await source.ReadRecentReportsAsync(CancellationToken.None);
        Assert.Equal(new Uri(CoverUrl), Assert.Single(catalogue.Reports));
        Assert.Equal(2, Assert.Single(catalogue.InvalidRows));
    }

    [Fact]
    public async Task ReportsCatalogueDriftWhenTheReportLinkLeavesTheOfficialSite()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone,
            catalogueLink: "https://www.senat.fr.example.org/rap/l25-520/l25-520.html"), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadRecentReportsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RejectsAnAnnexThatBelongsToAnotherReport()
    {
        var source = new SenatHearingObservations(new Pages(Heading, Standalone,
            link: "/rap/l25-521/l25-5217.html#toc11"), TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadRecentReportAsync(new Uri(CoverUrl), CancellationToken.None));
    }

    private sealed class Pages(string heading, string body, string link = "l25-5207.html#toc11",
        string appendixDate = "2026-03-05", string catalogueLink = CoverUrl, string catalogueLabel = "Rapport n° 520",
        string? coverContents = null, string? additionalCatalogueRow = null) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(SenatHearingObservations.Source, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Contains(request.RequestUri!.AbsoluteUri, new[] { CoverUrl, AppendixUrl, CatalogueUrl, NoticeUrl });
            if (request.RequestUri.AbsoluteUri == CatalogueUrl)
                return Reply(request, $"""
                    <html><body><article class="page"><ol class="list-group list-group-flush">
                    <li class="list-group-item"><h2 class="list-group-title">Les conventions</h2>
                    <a href="{catalogueLink}">{catalogueLabel}</a></li>
                    {additionalCatalogueRow}
                    <li class="list-group-item"><h2 class="list-group-title">Projet de loi de finances</h2>
                    <a href="/dossier-legislatif/pjlf_com.html">Tous les rapports budgétaires</a></li>
                    </ol></article></body></html>
                    """);
            if (request.RequestUri.AbsoluteUri == NoticeUrl)
                return Reply(request, $"""
                    <html><head><link rel="canonical" href="{CoverUrl}"></head><body></body></html>
                    """);

            var cover = request.RequestUri.AbsoluteUri == CoverUrl;
            var contents = cover
                ? coverContents ?? $"""<div id="toc"><ul><li><a href="{link}">{heading}</a></li></ul></div>"""
                : $"""<h2><span id="toc11"></span>{heading}</h2>{body}""";
            var html = $"""
                <!doctype html>
                <html><head><link rel="canonical" href="{CoverUrl}"></head>
                <body><header><div>
                <h1 class="page-title">Les conventions</h1>
                <p>Rapport n° 520 (2025-2026), déposé le <time date="{(cover ? "2026-03-05" : appendixDate)}">5 mars 2026</time></p>
                </div></header>
                <div class="page-content"><section class="section">{contents}</section></div>
                </body></html>
                """;
            return Reply(request, html);
        }

        private static Task<HttpResponseMessage> Reply(HttpRequestMessage request, string html) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
    }
}
