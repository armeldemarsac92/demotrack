using System.Net;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatHearingSearchTests
{
    private const string Results = "<span id=\"resultatRecherche\"></span>";
    private const string NoResults = "<h3><b>Il n'y a aucun résultat pour cette recherche.</b></h3>";
    private const string MinutesUrl = "https://www.senat.fr/compte-rendu-commissions/20250512/ce_aides_publiques.html";
    private static readonly DateOnly AfterOn = new(2025, 1, 1);

    [Theory]
    [InlineData("https://www.senat.fr/rap/r25-702/r25-702.html", "r25-702:hearings")]
    [InlineData("https://www.senat.fr/notice-rapport/2025/r25-702-notice.html", "r25-702:hearings")]
    [InlineData("https://www.senat.fr.example.org/rap/r25-702/r25-702.html", null)]
    [InlineData(MinutesUrl, null)]
    public void ReadsTheSamePublicationScopeFromTheOfficialReportCoverAndNotice(string url, string? scope) =>
        Assert.Equal(scope, SenatHearingObservations.ReadReportScope(new Uri(url)));

    [Fact]
    public async Task FindsThreeDistinctOfficialReportsAndThreeCommissionMinutesInSearchOrder()
    {
        using var provider = new SearchPage(Page(Results + """
            <section id="RapportsInfo"><ol>
            <li><a href="/basile/visio.do?id=1">Détail</a><a href="/rap/r25-702/r25-7027.html#toc8">Rapport</a></li>
            <li><a href="/rap/r25-702/r25-702.html">Doublon</a></li>
            <li><a href="https://www.senat.fr.example.org/rap/r25-703/r25-703.html">Autre site</a></li>
            <li><a href="/rap/r25-703/r25-704.html">Autre rapport</a></li>
            <li><a href="/rap/r25-703/r25-703.html?ref=autre">Autre URL</a></li>
            <li><a href="/notice-rapport/2025/r25-701-notice.html">Notice</a></li>
            <li><a href="/rap/r25-704/r25-704.html">Couverture</a></li>
            <li><a href="/rap/r25-705/r25-705.html">Quatrième rapport</a></li>
            </ol></section>
            <section id="AutresCRCom"><ol>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250512/ce_aides_publiques.html&amp;idtable=autre">Compte rendu</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250512/ce_aides_publiques.html">Doublon</a></h3></li>
            <li><h3><a href="https://www.senat.fr.example.org/basile/visio.do?id=c/compte-rendu-commissions/20250512/tiers.html">Autre site</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250231/eco.html">Date invalide</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250512/../../rap/r25-703.html">Autre chemin</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250512/ambigue.html&amp;id=autre">Deux identifiants</a></h3></li>
            <li><h3><a href="visio.do?id=c%2Fcompte-rendu-commissions%2F20250505%2Feco.html">Deuxième compte rendu</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250428/fin.html">Troisième compte rendu</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250421/europ.html">Quatrième compte rendu</a></h3></li>
            </ol></section>
            <section id="DosLeg"><ol><li><a href="/rap/r25-706/r25-706.html">Autre section</a></li></ol></section>
            """));

        var search = await SearchAsync(provider);
        var matches = search.Matches;

        Assert.True(search.Incomplete);
        Assert.Equal(["https://www.senat.fr/rap/r25-702/r25-702.html", "https://www.senat.fr/rap/r25-701/r25-701.html",
            "https://www.senat.fr/rap/r25-704/r25-704.html"], matches.Where(result => result.Kind == SenateHearingSearchKind.Report)
            .Select(result => result.Url.AbsoluteUri));
        Assert.Equal([MinutesUrl, "https://www.senat.fr/compte-rendu-commissions/20250505/eco.html",
            "https://www.senat.fr/compte-rendu-commissions/20250428/fin.html"], matches
            .Where(result => result.Kind == SenateHearingSearchKind.CommissionMinutes).Select(result => result.Url.AbsoluteUri));
    }

    [Theory]
    [InlineData(3, 3, false)]
    [InlineData(4, 3, true)]
    [InlineData(3, 4, true)]
    public async Task MarksSearchIncompleteWhenASectionExceedsItsDistinctDocumentLimit(int reportCount, int minutesCount,
        bool incomplete)
    {
        var reports = string.Concat(Enumerable.Range(1, reportCount).Append(1).Select(number =>
            $"<li><a href=\"/rap/r25-70{number}/r25-70{number}.html\">Rapport</a></li>"));
        var minutes = string.Concat(Enumerable.Range(1, minutesCount).Append(1).Select(number =>
            $"<li><h3><a href=\"visio.do?id=c/compte-rendu-commissions/20250512/com{number}.html\">Compte rendu</a></h3></li>"));
        using var provider = new SearchPage(Page(Results + $"""
            <section id="RapportsInfo"><p class="text-muted">{reportCount + 1} rapports d'information</p><ol>{reports}</ol></section>
            <section id="AutresCRCom"><p class="text-muted">{minutesCount + 1} comptes rendus des commissions</p><ol>{minutes}</ol></section>
            """));

        var search = await SearchAsync(provider);

        Assert.Equal(incomplete, search.Incomplete);
        Assert.Equal(3, search.Matches.Count(result => result.Kind == SenateHearingSearchKind.Report));
        Assert.Equal(3, search.Matches.Count(result => result.Kind == SenateHearingSearchKind.CommissionMinutes));
    }

    [Theory]
    [InlineData(NoResults)]
    [InlineData(Results + "<section id=\"DosLeg\"><a href=\"/rap/r25-701/r25-701.html\">Dossier</a></section>")]
    [InlineData(Results + "<section id=\"AutresCRCom\"><p>0 compte rendu des commissions</p><nav><a href=\"?off=10\">Suivant</a></nav></section>")]
    public async Task RecognizesAnOfficialSearchWithoutReportResults(string results)
    {
        using var provider = new SearchPage(Page(results));

        var search = await SearchAsync(provider);

        Assert.Empty(search.Matches);
        Assert.False(search.Incomplete);
    }

    [Fact]
    public async Task KeepsRecognizedReportsWhenAnotherResultRowCannotBeRead()
    {
        using var provider = new SearchPage(Page(Results + """
            <section id="RapportsInfo"><ol>
            <li><a href="/rap/r25-702/r25-702.html">Rapport</a></li>
            <li><a href="/basile/visio.do?id=1">Détail</a></li>
            </ol></section>
            """));

        var search = await SearchAsync(provider);

        Assert.True(search.Incomplete);
        Assert.Equal("https://www.senat.fr/rap/r25-702/r25-702.html", Assert.Single(search.Matches).Url.AbsoluteUri);
    }

    [Fact]
    public async Task MarksThePresentButUnreadableMinutesSectionIncomplete()
    {
        using var provider = new SearchPage(Page(Results + """
            <section id="RapportsInfo"><ol>
            <li><a href="/rap/r25-702/r25-702.html">Rapport</a></li>
            </ol></section>
            <section id="AutresCRCom"><p>1 compte rendu des commissions</p><ul><li>Compte rendu</li></ul></section>
            """));

        var search = await SearchAsync(provider);

        Assert.True(search.Incomplete);
        Assert.Equal(SenateHearingSearchKind.Report, Assert.Single(search.Matches).Kind);
    }

    [Fact]
    public async Task KeepsSearchIncompleteWhenTheProviderAdvertisesMoreDocumentsThanItShows()
    {
        using var provider = new SearchPage(Page(Results + """
            <section id="RapportsInfo">
            <p class="text-muted">2 rapports d'information affichés sur les 4 trouvés</p>
            <ol><li><a href="/rap/r25-702/r25-702.html">Rapport</a></li>
            <li><a href="/rap/r25-702/r25-702.html">Doublon</a></li></ol></section>
            <section id="AutresCRCom">
            <p class="text-muted">1 compte rendu des commissions</p>
            <ol><li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250512/ce_aides_publiques.html">Compte rendu</a></h3></li></ol>
            </section>
            """));

        var search = await SearchAsync(provider);

        Assert.True(search.Incomplete);
        Assert.Equal(2, search.Matches.Count);
    }

    [Theory]
    [InlineData("01/01/2025", "01/01/2024")]
    [InlineData("value=\"custom\" selected", "value=\"20 ans\" selected")]
    [InlineData("name=\"rch\" value=\"gs\"", "name=\"rch\" value=\"rs\"")]
    public async Task RejectsAnEmptyResultForAReplacedSearchQuery(string original, string replacement)
    {
        using var provider = new SearchPage(Page(NoResults).Replace(original, replacement, StringComparison.Ordinal));

        await Assert.ThrowsAsync<InvalidDataException>(() => SearchAsync(provider));
    }

    [Fact]
    public async Task SkipsMinutesTooOldToContainAHearingAfterTheCutoff()
    {
        using var provider = new SearchPage(Page(Results + """
            <section id="AutresCRCom"><p class="text-muted">3 comptes rendus des commissions</p><ol>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20241223/eco.html">Semaine terminée</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20241230/eco.html">Semaine du seuil</a></h3></li>
            <li><h3><a href="visio.do?id=c/compte-rendu-commissions/20250106/eco.html">Semaine suivante</a></h3></li>
            </ol></section>
            """));

        var search = await SearchAsync(provider);

        Assert.False(search.Incomplete);
        Assert.Equal(["/compte-rendu-commissions/20241230/eco.html", "/compte-rendu-commissions/20250106/eco.html"],
            search.Matches.Select(result => result.Url.AbsolutePath));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public async Task ResumesTheFullReportListAndRejectsAnEchoOfTheWrongPage(int activePage, bool incomplete)
    {
        const string request = "https://www.senat.fr/basile/rechercheRapport.do?off=10&rch=rs&dp=custom" +
            "&de=01%2F01%2F2025&au=19%2F07%2F2026&unk=%22Z%C3%A9phyron%20Nimb%C3%A9toile%22&aff=ens";
        var html = Page($"""
            <div class="container">
              <div><a href="/basile/abonnement/alerte/creation.do?rch=rs&amp;_c=%22Z%C3%A9phyron%20Nimb%C3%A9toile%22&amp;dp=custom&amp;aff=ens&amp;de=20250101&amp;au=20260719&amp;off=10">Alerte</a></div>
              {Results}
              <p><strong>11 rapports d'information</strong> trouvés <strong>du 01/01/2025 au 19/07/2026</strong></p>
              <section>
                <h2>Rapports d'information</h2>
                <p class="text-muted">11 rapports</p>
                <ol><li><h3><a href="visio.do?id=r25-7112">Rapport</a></h3>
                <a href="/rap/r25-711/r25-7112.html#toc8">Dernier rapport</a></li></ol>
                <nav aria-label="Pagination"><ul><li aria-current="page">{activePage}</li></ul></nav>
              </section>
            </div>
            """, category: "rs", displayInput: """<input name="aff" value="ens">""");
        using var provider = new SearchPage(html, request);
        var senate = new SenatHearingObservations(provider, new SearchClock());

        var page = await senate.ReadAffiliationCategoryPageAsync(" Zéphyron ", "Nimbétoile", AfterOn,
            new DateOnly(2026, 7, 19), SenateHearingSearchKind.Report, 10, CancellationToken.None);

        Assert.Equal(incomplete, page.Incomplete);
        Assert.Null(page.NextOffset);
        if (incomplete)
            Assert.Empty(page.Rows);
        else
            Assert.Equal("/rap/r25-711/r25-711.html", Assert.Single(page.Rows)?.Url.AbsolutePath);
    }

    [Theory]
    [InlineData("<h1>Erreur</h1>")]
    [InlineData(Results + "<section id=\"RapportsInfo\"><p>Rapports</p></section>")]
    [InlineData(Results + "<section id=\"RapportsInfo\"><ol><li><a href=\"/basile/visio.do?id=1\">Rapport</a></li></ol></section>")]
    public async Task RejectsAnUnexpectedPageAsProviderDrift(string results)
    {
        using var provider = new SearchPage(Page(results));

        await Assert.ThrowsAsync<InvalidDataException>(() => SearchAsync(provider));
    }

    [Fact]
    public async Task PublishesTheWholeMinutesWithExactDatesAndAnchorsForNominalHearings()
    {
        const string audition = "Audition de la Direction générale de la concurrence de la Commission européenne - M. Olivier Guersent, directeur général en visioconférence";
        const string candidate = "Audition de Mme Alice Martin, candidate à la présidence de la Commission européenne";
        const string group = "Audition de MM. Olivier Guersent et Pierre Dupont";
        const string debate = "Débat sur la concurrence";
        const string secondAudition = "Audition de M. Olivier Guersent, directeur général de la concurrence à la Commission européenne";
        const string former = "Audition de M. Pierre Dupont, directeur de la Commission européenne";
        using var provider = new SearchPage($"""
            <html><head><title>Commission d’enquête : compte rendu de la semaine du 12 mai 2025</title></head><body>
            <header><h1 class="page-title">COMPTES RENDUS DE LA COMMISSION D’ENQUÊTE</h1></header>
            <div class="page-content"><div class="container">
            <ul class="list-links"><li><a href="#toc1">Mercredi 14 mai 2025</a><ul class="list-links">
            <li><a href="#toc2">{audition}</a></li><li><a href="#toc3">{candidate}</a></li>
            <li><a href="#toc4">{group}</a></li><li><a href="#toc5">{debate}</a></li></ul></li>
            <li><a href="#toc6">Jeudi 15 mai 2025</a><ul class="list-links">
            <li><a href="#toc7">{secondAudition}</a></li><li><a href="#toc8">{former}</a></li></ul></li></ul>
            <a name="toc1"></a><h2>Mercredi 14 mai 2025</h2><div class="sh_indent">
            <a name="toc2"></a><h3>{audition}</h3>
            <a name="par792"></a><p><strong>M. Pierre Dupont, président</strong>. - Nous ouvrons l’audition.</p>
            <a name="par801"></a><p><strong>M. Olivier Guersent, directeur général de la concurrence à la Commission européenne</strong>. - Je vous remercie.</p>
            <a name="par802"></a><p><strong>M. Olivier Guersent</strong>. - Nous examinerons la nomination de Mme Alice Martin.</p>
            <a name="toc3"></a><h3>{candidate}</h3>
            <a name="par803"></a><p><strong>Mme Alice Martin, présidente de la Commission européenne</strong>. - Je suis candidate.</p>
            <a name="toc4"></a><h3>{group}</h3>
            <a name="par804"></a><p><strong>M. Olivier Guersent, ancien directeur de la Commission européenne</strong>. - Je vous remercie.</p>
            <a name="toc5"></a><h3>{debate}</h3>
            <a name="par805"></a><p><strong>M. Pierre Dupont, directeur de la Commission européenne</strong>. - Je vous remercie.</p>
            </div>
            <a name="toc6"></a><h2>Jeudi 15 mai 2025</h2>
            <a name="toc7"></a><h3>{secondAudition}</h3>
            <a name="par806"></a><p><strong>M. Olivier Guersent</strong>. - Je vous remercie.</p>
            <a name="toc8"></a><h3>{former}</h3>
            <a name="par807"></a><p><strong>M. Pierre Dupont, ancien directeur de la Commission européenne, aujourd’hui consultant</strong>. - Je vous remercie.</p>
            <a name="par808"></a><p><strong>M. Pierre Dupont</strong>. - Voici ma réponse.</p>
            </div></div></body></html>
            """, expectedUrl: MinutesUrl);
        var source = new SenatHearingObservations(provider, TimeProvider.System);

        var edition = await source.ReadCommissionMinutesAsync(new Uri(MinutesUrl), CancellationToken.None);

        var snapshot = Assert.IsType<ObservationSnapshot>(edition.Snapshot);
        var people = snapshot.Observations.OfType<PersonObservation>().ToDictionary(item => item.SourceEntityId);
        var organizations = snapshot.Observations.OfType<OrganizationObservation>().ToDictionary(item => item.SourceEntityId);
        var positions = snapshot.Observations.OfType<PositionObservation>().ToArray();
        Assert.Equal(2, people.Count);
        Assert.Equal(2, organizations.Count);
        Assert.Equal(2, positions.Length);
        Assert.All(positions, item =>
        {
            var person = people[item.PersonKey];
            var organization = organizations[item.OrganizationKey!];
            Assert.Equal("Olivier Guersent", person.FamilyName);
            Assert.Equal("Commission européenne", organization.DisplayName);
            Assert.Equal(item.AffiliationHearingOn, person.Evidence.ObservedOn);
            Assert.Equal(item.AffiliationHearingOn, organization.Evidence.ObservedOn);
        });
        var position = positions[0];
        var date = new DateOnly(2025, 5, 14);
        Assert.Equal("Commission européenne", position.AffiliationOrganizationLabel);
        Assert.Equal("directeur général de la concurrence", position.Title);
        Assert.Equal($"{MinutesUrl}#par801 / audition du 2025-05-14", position.Evidence.Locator);
        Assert.Equal(date, position.Evidence.ObservedOn);
        Assert.Equal(date, position.AffiliationHearingOn);
        Assert.Equal("unknown", position.TemporalStatus);
        Assert.Null(position.EffectiveFrom);
        Assert.Null(position.EffectiveTo);
        Assert.Equal(new DateOnly(2025, 5, 15), positions[1].AffiliationHearingOn);
        Assert.Equal($"{MinutesUrl}#toc7 / audition du 2025-05-15", positions[1].Evidence.Locator);
        Assert.Null(snapshot.Document.PublishedOn);
        Assert.Equal(MinutesUrl, snapshot.Document.Url);
        Assert.Equal("commission-minutes:20250512/ce_aides_publiques.html", snapshot.PublicationScope);
        Assert.Equal([MinutesUrl], Assert.IsType<string[]>(snapshot.DocumentWithdrawalAliases));
        Assert.All(snapshot.Observations, observation => Assert.True(observation.Evidence.IsPublic));
    }

    [Fact]
    public async Task AnExplicitFormerRoleCanReplaceTheLastClaimOnlyWithValidHearingEvidence()
    {
        const string current = "directeur général de la Commission européenne";
        const string former = "ancien directeur général de la Commission européenne, aujourd’hui consultant";
        var original = Assert.IsType<ObservationSnapshot>((await ReadMinutesAsync(current)).Snapshot);
        var corrected = Assert.IsType<ObservationSnapshot>((await ReadMinutesAsync(former)).Snapshot);

        Assert.Single(original.Observations.OfType<PositionObservation>());
        Assert.Empty(corrected.Observations);
        Assert.Equal(original.PublicationScope, corrected.PublicationScope);
        Assert.Equal(original.Document.Url, corrected.Document.Url);
        Assert.NotEqual(original.Document.Sha256, corrected.Document.Sha256);
        Assert.True(corrected.TrackDocumentCorrections);
        Assert.Null((await ReadMinutesAsync(former, hearingAnchor: "toc11")).Snapshot);
        Assert.Null((await ReadMinutesAsync(former, speechAnchor: "invalide")).Snapshot);

        static async Task<SenateHearingEdition> ReadMinutesAsync(string speechRole, string hearingAnchor = "toc2",
            string speechAnchor = "par1")
        {
            const string audition = "Audition de M. Olivier Guersent, directeur général de la Commission européenne";
            using var provider = new SearchPage($"""
                <html><head><title>Commission d’enquête : compte rendu de la semaine du 12 mai 2025</title></head><body>
                <header><h1 class="page-title">COMPTES RENDUS DE LA COMMISSION D’ENQUÊTE</h1></header>
                <div class="page-content"><div class="container">
                <ul class="list-links"><li><a href="#toc1">Mercredi 14 mai 2025</a><ul class="list-links">
                <li><a href="#toc2">{audition}</a></li></ul></li></ul>
                <a name="toc1"></a><h2>Mercredi 14 mai 2025</h2>
                <a name="{hearingAnchor}"></a><h3>{audition}</h3>
                <a name="{speechAnchor}"></a><p><strong>M. Olivier Guersent, {speechRole}</strong>. - Je vous remercie.</p>
                <a name="par2"></a><p><strong>M. Olivier Guersent</strong>. - Voici ma réponse.</p>
                </div></div></body></html>
                """, expectedUrl: MinutesUrl);
            return await new SenatHearingObservations(provider, TimeProvider.System)
                .ReadCommissionMinutesAsync(new Uri(MinutesUrl), CancellationToken.None);
        }
    }

    private static string Page(string results, string category = "gs", string displayInput = "") => $"""
        <html><body><main>
        <form name="rechercheForm"><input name="rch" value="{category}">{displayInput}<input id="f_search_keyword" name="unk" value="&quot;Zéphyron Nimbétoile&quot;">
        <select name="dp"><option value="custom" selected>Personnaliser</option></select>
        <input id="f_date_period_start" name="de" value="01/01/2025"><input id="f_date_period_end" name="au" value="19/07/2026"></form>
        {results}</main>
        </body></html>
        """;

    private static Task<SenateHearingSearch> SearchAsync(SearchPage page) =>
        new SenatHearingObservations(page, new SearchClock()).SearchAffiliationsAsync(" Zéphyron ", "Nimbétoile", AfterOn,
            CancellationToken.None);

    private sealed class SearchClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 7, 18, 22, 30, 0, TimeSpan.Zero);
    }

    private sealed class SearchPage(string html, string expectedUrl =
        "https://www.senat.fr/basile/rechercheGlobale.do?rch=gs&dp=custom&de=01%2F01%2F2025&au=19%2F07%2F2026&unk=%22Z%C3%A9phyron%20Nimb%C3%A9toile%22") : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(SenatHearingObservations.Source, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(expectedUrl, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(html, Encoding.UTF8, "text/html")
            });
        }
    }
}
