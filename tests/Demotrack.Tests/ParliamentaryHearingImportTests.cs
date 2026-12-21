using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ParliamentaryHearingImportTests
{
    private const string Source = SenatHearingObservations.Source;
    private const string Url = "https://www.senat.fr/compte-rendu-commissions/20250324/cult.html";
    private const string Date = "Mercredi 26 mars 2025";
    private const string Label = "Mme Alix Personnefictive, directrice du Conseil fictif";
    private const string Role = "directrice";
    private const string Firm = "Conseil fictif";
    private static readonly string HTML = $"""
        <!doctype html><html><head><meta charset="utf-8"><title>Culture</title></head>
        <body><header><h1 class="page-title">COMPTES RENDUS DE LA COMMISSION</h1></header>
        <div class="page-content"><div class="container">
          <ul class="list-links"><li><a href="#toc1">{Date}</a><ul>
            <li><a href="#toc2">Audition commune</a></li><li><a href="#toc3">Débat</a></li>
          </ul></li></ul>
          <a name="toc1"></a><h2>{Date}</h2><h3 id="toc2">Audition commune</h3>
          <a name="par8"></a><p><strong>{Label}</strong>. – Je remercie <strong>une personne tierce</strong>.</p>
          <h3 id="toc3">Débat</h3><a name="par9"></a><p><strong>Une autre personne</strong>. – Intervention.</p>
        </div></div></body></html>
        """;

    [Theory]
    [InlineData("assemblee-hearings", "2025-01-01", true)]
    [InlineData("assemblee-hearings", "publication:2025-01-01..2025-01-31", true)]
    [InlineData("assemblee-hearings", "publication:2025-01-01..2025-02-01", false)]
    [InlineData("assemblee-hearings", "2024-01-01", false)]
    [InlineData("senat-hearings", "2025-01-01..2025-01-31", true)]
    [InlineData("senat-hearings", "/rap/r24-999/r24-9991.html", true)]
    [InlineData("senat-hearings", "https://example.test/rap/r24-999/r24-9991.html", false)]
    public void SelectorsHaveSourceSpecificBoundaries(string source, string selector, bool expected) =>
        Assert.Equal(expected, SourceCatalog.Get(source).ValidArchive!(selector));

    [Fact]
    public void ManualAndScheduledOperationsShareCataloguesAndSearchRequiresPermission()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        foreach (var source in new[] { AssembleeHearingConnector.Source, Source })
        {
            var adapter = SourceCatalog.Get(source);
            Assert.NotNull(adapter.Import);
            Assert.True(adapter.AcceptsArchive);
            Assert.True(adapter.ValidArchive!("auto"));
            Assert.False(adapter.ValidArchive!("invalid"));
            Assert.NotNull(EnrichmentCatalog.Find(source));
            Assert.Contains(CanonicalWorker.EnabledSchedules(configuration), item => item.Source == source);
        }
        var kind = SenateHearingReader.SearchKind;
        Assert.NotNull(EnrichmentCatalog.Find(kind));
        Assert.DoesNotContain(EnrichmentCatalog.Scheduled(configuration), job => job.Kind == kind);
        configuration[ParliamentaryHearingImport.SearchEnabled(kind)] = "true";
        Assert.Contains(EnrichmentCatalog.Scheduled(configuration), job => job.Kind == kind);
        configuration[$"Sync:Sources:{Source}"] = "false";
        Assert.DoesNotContain(EnrichmentCatalog.Scheduled(configuration), job => job.Kind == kind);
        Assert.DoesNotContain(CanonicalWorker.EnabledSchedules(configuration), item => item.Source == Source);
    }

    [Fact]
    public async Task SenateAnnexChecksItsCoverAndAnExplicitHearingDate()
    {
        const string coverUrl = "https://www.senat.fr/rap/r24-999/r24-999.html";
        const string path = "/rap/r24-999/r24-9991.html";
        const string appendixUrl = "https://www.senat.fr" + path;
        const string heading = "LISTE DES PERSONNES ENTENDUES";
        var cover = SenateReportDocument(coverUrl, $"<ul><li><a href=\"{path}#toc1\">{heading}</a></li></ul>");
        var appendix = SenateReportDocument(coverUrl, $"<h2><a id=\"toc1\"></a>{heading}</h2><p>{Date}</p><p>{Label}</p><h2>Autre section</h2><p>Texte hors audition.</p>");
        var handler = new DelegatePage(request => new StringContent(request.RequestUri!.AbsoluteUri == coverUrl ? cover : appendix,
            Encoding.UTF8, "text/html"));
        var collector = new SenatHearingObservations(handler, TimeProvider.System);
        var asset = Assert.IsType<HearingAsset>((await collector.ReadManualReportAsync(path, default)).Asset);
        Assert.Null(asset.Document.PublishedOn);
        Assert.Equal(new DateOnly(2025, 4, 5), asset.DepositedOn);
        Assert.Equal(["toc1@p1", "toc1@p2"], asset.Passages.Select(p => p.Locator));
        var proof = new HearingAnnexProof(asset.Scope, appendixUrl, coverUrl, asset.Passages.Select(p => p.Locator).ToArray(), asset.DepositedOn);
        var texts = asset.Passages.Select(p => p.Text).ToArray();
        var adapter = SourceCatalog.Get(Source).HearingProof;
        Assert.True(proof.Matches(adapter, appendixUrl, asset.Document.Sha256, Encoding.UTF8.GetBytes(appendix), texts));
        Assert.False(proof.Matches(adapter, appendixUrl, asset.Document.Sha256, Encoding.UTF8.GetBytes(appendix.Replace(Label, "Texte altéré.")), texts));
        Assert.False(proof.Matches(SourceCatalog.Get(AssembleeHearingConnector.Source).HearingProof,
            appendixUrl, asset.Document.Sha256, Encoding.UTF8.GetBytes(appendix), texts));
        var subject = appendixUrl + "#toc1@p2";
        var review = new PositionVerification(1, [1, 2], "exercice", Role, Firm, PositionKind: "professional_affiliation",
            HearingOn: new DateOnly(2025, 3, 26), HearingDatePassage: 1);
        Assert.True(proof.MatchesDate(review, subject, texts, DateOnly.FromDateTime(DateTime.UtcNow), asset.Passages));
        Assert.False(proof.MatchesDate(review with { HearingOn = new DateOnly(2025, 3, 27) }, subject, texts, DateOnly.FromDateTime(DateTime.UtcNow), asset.Passages));
        Assert.True(proof.MatchesDate(review with { HearingOn = null, HearingDatePassage = null }, subject, texts, DateOnly.FromDateTime(DateTime.UtcNow), asset.Passages));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnnexReviewDoesNotCrossAnOmittedSession(bool assembly)
    {
        const string heading = "Liste des personnes entendues";
        const string secondDate = "Jeudi 27 mars 2025";
        const string key = "RINFANR5L17B0101";
        const string senateScope = "r24-999:hearings";
        const string senateCover = "https://www.senat.fr/rap/r24-999/r24-999.html";
        var url = assembly ? AssembleeHearingConnector.OfficialReportUrl(key).AbsoluteUri : "https://www.senat.fr/rap/r24-999/r24-9991.html";
        var anchor = assembly ? "_Toc101" : "toc1";
        var rows = $"<h2 id=\"{anchor}\">{heading}</h2><p>{Date}</p><p>{secondDate}</p><p>{Label}</p>";
        var html = assembly ? $"<!DOCTYPE html><html><body><div class=\"assnatSection2\">{rows}</div></body></html>" : $"""
            <!doctype html><html><head><link rel="canonical" href="{senateCover}"></head><body>
            <header><h1 class="page-title">Rapport fictif</h1><p>Rapport n° 999 (2024-2025), déposé le <time date="2025-04-05">5 avril 2025</time></p></header>
            <div class="page-content"><section class="section">{rows}</section></div></body></html>
            """;
        var proof = new HearingAnnexProof(assembly ? key : senateScope, url, assembly ? url : senateCover,
            [$"{anchor}@p1", $"{anchor}@p3"], new DateOnly(2025, 4, 5));
        var adapter = SourceCatalog.Get(assembly ? AssembleeHearingConnector.Source : Source).HearingProof!;
        var edition = Assert.IsType<HearingPassage[]>(adapter.ReadAnnex(proof, Encoding.UTF8.GetBytes(html)));
        Assert.Equal(3, edition.Length);
        var check = new PositionVerification(1, [1, 2], "exercice", Role, Firm, PositionKind: "professional_affiliation",
            HearingOn: new DateOnly(2025, 3, 26), HearingDatePassage: 1);
        Assert.False(proof.MatchesDate(check, url + "#" + proof.Locators[1], [Date, Label], new DateOnly(2025, 4, 5), edition));
        var correct = proof with { Locators = [$"{anchor}@p2", $"{anchor}@p3"] };
        Assert.True(correct.MatchesDate(check with { HearingOn = new DateOnly(2025, 3, 27) }, url + "#" + correct.Locators[1],
            [secondDate, Label], new DateOnly(2025, 4, 5), edition));
        Assert.True(proof.MatchesDate(check with { HearingOn = null, HearingDatePassage = null }, url + "#" + proof.Locators[1],
            [Date, Label], new DateOnly(2025, 4, 5), edition));
        var source = new ObservationDocument(proof.Scope, "qualification", "Producteur fictif", "Rapport fictif",
            url, "Licence fictive", DateTimeOffset.UtcNow, null, new string('a', 64));
        var asset = new HearingAsset(source, proof.DepositedOn, proof.Cover, edition);
        RawCitation[] citations = [new(1, Date), new(2, Label)];
        var publication = Assert.Single(HearingAdmission.Publications(Guid.NewGuid(), new string('a', 64), Guid.NewGuid(),
            [new(1, "exercice", "affirme", "Alix Personnefictive", Role, Firm)], [new(Label, citations)],
            [new(Role, Firm, null, null, true, true, citations, N: 1, Titulaire: "Alix Personnefictive", Nature: "exercice",
                Prenom: "Alix", Nom: "Personnefictive", PassageTitulaire: 2, Audition: new(Date, "2025-03-26"), PassageAudition: 1)],
            proof, [Date, Label], new DateOnly(2025, 4, 5), HearingRelease.DatedAffiliation, edition: asset));
        Assert.Null(Assert.Single(publication.Facts).HearingOn);
    }

    [PostgreSqlFact]
    public Task OfflineHearingsDoNotStarveReadingOrIndependentReview() => WithDatabase(async (dataSource, db) =>
    {
        var proofs = new[] { new { passage = 2, citation = Label } };
        using var replies = new BatchReplies(
            JsonSerializer.Serialize(new { fait = Label, preuves = proofs }),
            JsonSerializer.Serialize(new { n = 1, nature = "exercice", modalite = "affirme", titulaire = "Alix Personnefictive", fonction = Role, organisme = Firm }),
            JsonSerializer.Serialize(new
            {
                n = 1,
                nature = "exercice",
                titulaire = "Alix Personnefictive",
                prenom = "Alix",
                nom = "Personnefictive",
                fonction = Role,
                organisme = Firm,
                debut = (string?)null,
                fin = (string?)null,
                affirmee = true,
                seule = true,
                passageTitulaire = 2,
                preuves = proofs
            }));
        using var responses = new HttpClient(replies);
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
        }).Build();
        using var factory = new DelegatePage(_ => new StringContent(HTML, Encoding.UTF8, "text/html"));
        var senate = new SenatHearingObservations(factory, TimeProvider.System);
        var service = HearingReaderTests.Service(dataSource, config, new AssembleeHearingConnector(factory, TimeProvider.System),
            senate, new DocumentExtraction(dataSource, luna), TimeProvider.System);
        var batchSource = ParliamentaryHearingImport.BatchSource(config, SenateHearingReader.Definition);
        var grants = Enumerable.Range(0, 21).Select(i => SenateHearingReader.Definition.Authorizations + $":{i}:").ToArray();
        for (var i = 0; i < grants.Length; i++)
        {
            var url = Url.Replace("cult.html", $"cult{i}.html");
            var asset = Assert.IsType<HearingAsset>((await senate.ReadCommissionMinutesAsync(new Uri(url), default)).Asset);
            config[grants[i] + "Id"] = url + "|toc1,par8";
            config[grants[i] + "Sha256"] = asset.Document.Sha256;
            config[grants[i] + "Reference"] = "qualification";
            config[grants[i] + "Destination"] = luna.Destination;
            config[grants[i] + "MayUpload"] = (i == 20).ToString();
            Assert.True(await service.CaptureAsync(Source, asset, "manual_import", default));
        }
        async Task PollTwiceAsync()
        {
            await service.EnrichAsync(Source, default);
            await service.EnrichAsync(Source, default);
        }
        await PollTwiceAsync();
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.True(await BatchReplies.DrainAsync(dataSource, luna, batchSource));
        await PollTwiceAsync();
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.True(await BatchReplies.DrainAsync(dataSource, luna, batchSource));
        await PollTwiceAsync();
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.enrichment_request WHERE kind = 'document-admission' AND outcome = 'review-pending'"));

        foreach (var grant in grants)
        {
            config[grant + "MayPublish"] = "true";
            config[grant + "PublishFields"] = HearingRelease.DatedAffiliation;
        }
        config[grants[20] + "MayUpload"] = "false";
        await service.EnrichAsync(Source, default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        config[grants[20] + "MayUpload"] = "true";
        await PollTwiceAsync();
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.True(await BatchReplies.DrainAsync(dataSource, luna, batchSource));
        // Local reuse must still work when new paid submissions cannot be admitted.
        await db.ExecuteAsync("UPDATE knowledge.document_analysis_daily_budget SET settled_usd = @limit", new { limit = OpenAiBudget.DailyLimitUsd });
        await PollTwiceAsync();
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.enrichment_request WHERE kind = 'document-admission' AND outcome = 'admitted'"));
        Assert.Equal(3, replies.Calls);
    }, qualification: false);

    [PostgreSqlFact]
    public Task AuthorizedMinutesUseCommonReadingAndWithdrawal() => Minutes(Source);

    [PostgreSqlFact]
    public Task OtherProducerKeepsTheMinutesDateUntilWithdrawal() => Minutes("other-" + Source);

    private static Task Minutes(string source) => WithDatabase(async (dataSource, db) =>
    {
        var answers = new Queue<string>();
        var replies = new BatchReplies(_ => answers.Dequeue());
        using var responses = new HttpClient(replies);
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
        }).Build();
        using var factory = new DelegatePage(request =>
        {
            Assert.Equal(Url, request.RequestUri!.AbsoluteUri);
            return new StringContent(HTML, Encoding.UTF8, "text/html");
        });
        var senate = new SenatHearingObservations(factory, TimeProvider.System);
        var extraction = new DocumentExtraction(dataSource, luna);
        var service = HearingReaderTests.Service(dataSource, configuration,
            new AssembleeHearingConnector(factory, TimeProvider.System), senate, extraction, TimeProvider.System, otherProducer: source != Source);
        var asset = Assert.IsType<HearingAsset>((await senate.ReadCommissionMinutesAsync(new Uri(Url), default)).Asset);
        Assert.Null(asset.Document.PublishedOn);
        Assert.Equal(["toc1", "par8"], asset.Passages.Select(p => p.Locator));
        Assert.True(await service.CaptureAsync(source, asset, "manual_import", default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
        Assert.Equal(0, replies.Calls);

        var grant = SenateHearingReader.Definition.Authorizations + ":0:";
        configuration[grant + "Id"] = Url + "|toc1,par8";
        configuration[grant + "Sha256"] = asset.Document.Sha256;
        configuration[grant + "Reference"] = "qualification";
        configuration[grant + "Destination"] = luna.Destination;
        configuration[grant + "MayPublish"] = "true";
        await service.EnrichAsync(source, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        Assert.Equal(0, replies.Calls);
        configuration[grant + "MayUpload"] = "true";
        Assert.False(await service.CaptureAsync(source, asset, "manual_import", default));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
        answers.Enqueue(JsonSerializer.Serialize(new
        {
            fait = Label,
            preuves = new[] { new { passage = 2, citation = Label } }
        }));
        answers.Enqueue(JsonSerializer.Serialize(new
        {
            n = 1,
            nature = "exercice",
            modalite = "affirme",
            titulaire = "Alix Personnefictive",
            fonction = Role,
            organisme = Firm
        }));
        Assert.Equal("review-pending", await HearingReaderTests.DrainEnrichmentAsync(dataSource, configuration, luna, service, source));
        Assert.Equal(2, replies.Calls);
        var approval = await db.QuerySingleAsync<DocumentApproval>("""
            SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256" FROM ingestion.available_document_reading
            """);
        var (attempt, fingerprint) = await db.QuerySingleAsync<(Guid, string)>("""
            SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex')
            FROM knowledge.document_normalized_facts WHERE document_id = @DocumentId
            """, approval);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));
        var hearing = asset.Passages[1].Hearing!;
        var publication = new DocumentPublication(attempt, fingerprint, hearing.Reference(Url), "Alix", "Personnefictive", "hearing",
            [new PositionVerification(1, [2], "exercice", Role, Firm)], true, Encoding.UTF8.GetBytes(HTML));
        var admission = new DocumentAdmission(dataSource);
        Assert.Null(await admission.AcceptAsync(approval, publication with { GivenName = "Autre" }, default));
        Assert.Null(await admission.AcceptAsync(approval, publication, default));
        configuration[grant + "PublishFields"] = HearingRelease.DatedAffiliation;
        answers.Enqueue(JsonSerializer.Serialize(new
        {
            n = 1,
            nature = "exercice",
            titulaire = "Alix Personnefictive",
            prenom = "Alix",
            nom = "Personnefictive",
            fonction = Role,
            organisme = Firm,
            debut = (string?)null,
            fin = (string?)null,
            affirmee = true,
            seule = true,
            passageTitulaire = 2,
            preuves = new[] { new { passage = 2, citation = Label } }
        }));
        Assert.Equal("accepted", await HearingReaderTests.DrainEnrichmentAsync(dataSource, configuration, luna, service, source));
        Assert.Equal(3, replies.Calls);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE hearing_review_id IS NOT NULL AND withdrawn_at IS NULL"));
        Assert.Equal(new DateOnly(2025, 3, 26), DateOnly.FromDateTime(await db.QuerySingleAsync<DateTime>(
            "SELECT hearing_on::timestamp FROM read_model.hearing")));
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", Url, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.hearing"));
        Assert.Null(await admission.AcceptAsync(approval, publication, default));
        Assert.Equal(3, replies.Calls);
        configuration["Canonical:ParliamentaryAffiliationSearch:senate-affiliation-search:Enabled"] = "true";
        Assert.Equal("unchanged", await service.EnrichAsync(SenateHearingReader.SearchKind, default));
    }, qualification: false);

    [PostgreSqlFact]
    public Task AssemblyCatalogueProofAndCorrectionKeepDistinctDates() => AssemblyCatalogueProofAndCorrection(publish: false);

    [PostgreSqlFact]
    public Task AssemblyAnnexReleasesUndatedAffiliation() => AssemblyCatalogueProofAndCorrection(publish: true);

    [PostgreSqlFact]
    public Task AssemblyReportPageReleasesVerifiedAffiliation() => AssemblyCatalogueProofAndCorrection(publish: true, pdf: true);

    [PostgreSqlFact]
    public Task OtherProducerKeepsTheReportPageUndatedUntilWithdrawal() =>
        AssemblyCatalogueProofAndCorrection(publish: true, pdf: true, otherProducer: true);

    private static Task AssemblyCatalogueProofAndCorrection(bool publish, bool pdf = false, bool otherProducer = false) => WithDatabase(async (dataSource, db) =>
    {
        var assemblySource = (otherProducer ? "other-" : "") + AssembleeHearingConnector.Source;
        const string key = "RINFANR5L17B0101";
        var url = AssembleeHearingConnector.OfficialReportUrl(key).AbsoluteUri;
        var html = $"""
            <!DOCTYPE html><html lang="fr"><head><meta charset="utf-8"></head><body>
            <div class="assnatSection1">
                <p>N° 101</p><p>ASSEMBLÉE NATIONALE</p><p>RAPPORT D’INFORMATION</p>
                <p>Enregistré à la Présidence de l’Assemblée nationale le 16 octobre 2024</p>
            </div>
            <div class="assnatSection2">
                <h2 id="_Toc101">Liste des personnes entendues</h2><p>{Label}</p>
                <h2>Contributions écrites</h2><p>Texte hors audition.</p>
            </div></body></html>
            """;
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry($"json/document/{key}.json").Open();
            JsonSerializer.Serialize(entry, new
            {
                document = new
                {
                    uid = key,
                    classification = new { type = new { code = "RINF" } },
                    titres = new { titrePrincipal = "Rapport de qualification" },
                    cycleDeVie = new { chrono = new { dateDepot = "2024-10-16T00:00:00.000+02:00", datePublicationWeb = "2024-11-04T21:20:00.000+01:00" } }
                }
            });
        }
        var archive = buffer.ToArray();
        var pdfBuilder = new PdfDocumentBuilder();
        var font = pdfBuilder.AddStandard14Font(Standard14Font.Helvetica);
        var pdfPage = pdfBuilder.AddPage(PageSize.A4);
        pdfPage.AddText("LISTE DES PERSONNES ENTENDUES", 12, new PdfPoint(40, 750), font);
        pdfPage.AddText(Label, 12, new PdfPoint(40, 730), font);
        var pdfBytes = pdfBuilder.Build();
        HttpContent PdfContent()
        {
            var content = new ByteArrayContent(pdfBytes);
            content.Headers.ContentType = new("application/pdf");
            return content;
        }
        var handler = new DelegatePage(request => request.RequestUri == AssembleeHearingConnector.CatalogueUrl
            ? new ByteArrayContent(archive) : request.RequestUri!.AbsoluteUri.EndsWith(".pdf", StringComparison.Ordinal) ?
                PdfContent() : new StringContent(html, Encoding.UTF8, "text/html"));
        var assembly = new AssembleeHearingConnector(handler, TimeProvider.System);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
        }).Build();
        var answers = new Queue<string>();
        var replies = new BatchReplies(_ => answers.Dequeue());
        using var responses = new HttpClient(replies);
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var service = HearingReaderTests.Service(dataSource, config, assembly,
            new SenatHearingObservations(handler, TimeProvider.System), new DocumentExtraction(dataSource, luna), TimeProvider.System, otherProducer);
        var selector = "publication:2024-11-04..2024-11-04";
        Assert.Equal("accepted", (await service.ImportAsync(assemblySource, selector, default))!.Outcome);
        var (deposit, publication, license) = await db.QuerySingleAsync<(DateTime, DateTime, string)>("""
            SELECT c.deposited_on::timestamp, d.published_on::timestamp, d.license FROM ingestion.hearing_report_capture c
            JOIN ingestion.document d ON d.id = c.document_id
            """);
        Assert.Equal(new DateTime(2024, 10, 16), deposit);
        Assert.Equal(new DateTime(2024, 11, 4), publication);
        Assert.Contains("https://www.assemblee-nationale.fr/dyn/info-site", license);
        var grant = AssembleeHearingReader.Definition.Authorizations + ":0:";
        config[grant + "Id"] = url + "|_Toc101@p1" + (pdf ? "|page:1" : "");
        config[grant + "Sha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(html)));
        config[grant + "Reference"] = "qualification";
        config[grant + "Destination"] = luna.Destination;
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        if (publish)
            config[grant + "PublishFields"] = HearingRelease.Affiliation;
        Assert.Equal("unchanged", (await service.ImportAsync(assemblySource, selector, default))!.Outcome);
        answers.Enqueue(JsonSerializer.Serialize(new { fait = Label, preuves = new[] { new { passage = 1, citation = Label } } }));
        answers.Enqueue(JsonSerializer.Serialize(new
        {
            n = 1,
            nature = "exercice",
            modalite = "affirme",
            titulaire = "Alix Personnefictive",
            fonction = Role,
            organisme = Firm
        }));
        if (publish)
            answers.Enqueue(JsonSerializer.Serialize(new
            {
                n = 1,
                nature = "exercice",
                titulaire = "Alix Personnefictive",
                prenom = "Alix",
                nom = "Personnefictive",
                fonction = Role,
                organisme = Firm,
                debut = (string?)null,
                fin = (string?)null,
                affirmee = true,
                seule = true,
                passageTitulaire = 1,
                preuves = new[] { new { passage = 1, citation = Label } }
            }));
        Assert.Equal(publish ? "accepted" : "review-pending",
            await HearingReaderTests.DrainEnrichmentAsync(dataSource, config, luna, service, assemblySource));
        Assert.Equal(publish ? 3 : 2, replies.Calls);
        var approval = await db.QuerySingleAsync<DocumentApproval>("""
            SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256" FROM ingestion.available_document_reading
            """);
        var (attempt, fingerprint) = await db.QuerySingleAsync<(Guid, string)>("""
            SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex') FROM knowledge.document_normalized_facts
            WHERE document_id = @DocumentId
            """, approval);
        var review = new DocumentPublication(attempt, fingerprint, url + "#_Toc101@p1", "Alix", "Personnefictive", "hearing_list",
            [new PositionVerification(1, [1], "exercice", Role, Firm, PositionKind: "professional_affiliation")], true, Encoding.UTF8.GetBytes(html));
        var admission = new DocumentAdmission(dataSource);
        if (publish)
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE hearing_review_id IS NOT NULL AND withdrawn_at IS NULL"));
        else
        {
            Assert.Null(await admission.AcceptAsync(approval, review with { SubjectReference = url + "#_Toc101@p2" }, default));
            Assert.NotNull(await admission.AcceptAsync(approval, review, default));
        }
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.hearing WHERE hearing_on IS NULL"));
        if (pdf)
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.document_support s JOIN ingestion.document d ON d.id = s.document_id
                WHERE d.url LIKE '%.pdf#page=1' AND s.approved->>'Locator' = 'Liste des personnes entendues · page 1 · § 1'
                """));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_observation WHERE effective_from IS NOT NULL OR effective_to IS NOT NULL"));
        html = html.Replace("Texte hors audition.", "Texte corrigé.", StringComparison.Ordinal);
        Assert.Equal("accepted", (await service.ImportAsync(assemblySource, selector, default))!.Outcome);
        Assert.Null(await admission.AcceptAsync(approval, review, default));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        await new SnapshotStore(dataSource).WithdrawAsync(assemblySource, "observation", key, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.hearing"));
        if (otherProducer)
            return;
        html = "<body>Edition incomplète";
        Assert.Equal("partial", (await service.ImportAsync(assemblySource, "archive-retry:2024-11-04..2024-11-10", default))!.Outcome);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.hearing_collection_window WHERE archive AND split"));
        Assert.Equal("partial", (await service.ImportAsync(assemblySource, "archive", default))!.Outcome);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.hearing_collection_window WHERE archive AND split"));
        Assert.Equal("unchanged", (await service.ImportAsync(assemblySource, "auto", default))!.Outcome);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.hearing_collection_window WHERE automatic AND NOT archive AND complete"));
    }, qualification: !pdf);

    [PostgreSqlFact]
    public Task SenateAnnexReleasesOnlyCorroboratedAuthorizedAffiliation() => WithDatabase(async (dataSource, db) =>
    {
        const string coverUrl = "https://www.senat.fr/rap/r24-999/r24-999.html";
        const string path = "/rap/r24-999/r24-9991.html";
        const string appendixUrl = "https://www.senat.fr" + path;
        const string heading = "LISTE DES PERSONNES ENTENDUES";
        const string disputed = "M. Émile Exemple, directeur de l'Organisme fictif ou intervenant invité";
        var cover = SenateReportDocument(coverUrl, $"<ul><li><a href=\"{path}#toc1\">{heading}</a></li></ul>");
        var appendix = SenateReportDocument(coverUrl, $"<h2><a id=\"toc1\"></a>{heading}</h2><p>{Date}</p><p>{Label}</p><p>{disputed}</p>");
        var handler = new DelegatePage(request => new StringContent(request.RequestUri!.AbsoluteUri == coverUrl ? cover : appendix,
            Encoding.UTF8, "text/html"));
        var collector = new SenatHearingObservations(handler, TimeProvider.System);
        var asset = Assert.IsType<HearingAsset>((await collector.ReadManualReportAsync(path, default)).Asset);
        var answers = new Queue<string>();
        Action? onAnswer = null;
        var replies = new BatchReplies(_ =>
        {
            onAnswer?.Invoke();
            return answers.Dequeue();
        });
        using var responses = new HttpClient(replies);
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification"
        }).Build();
        var service = HearingReaderTests.Service(dataSource, config, new AssembleeHearingConnector(handler, TimeProvider.System),
            collector, new DocumentExtraction(dataSource, luna), TimeProvider.System);
        var grant = SenateHearingReader.Definition.Authorizations + ":0:";
        config[grant + "Id"] = appendixUrl + "|toc1@p1,toc1@p2,toc1@p3";
        config[grant + "Sha256"] = asset.Document.Sha256;
        config[grant + "Reference"] = "qualification";
        config[grant + "Destination"] = luna.Destination;
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        Assert.True(await service.CaptureAsync(Source, asset, "manual_import", default));
        answers.Enqueue(string.Join('\n',
            JsonSerializer.Serialize(new { fait = Label, preuves = new[] { new { passage = 1, citation = Date }, new { passage = 2, citation = Label } } }),
            JsonSerializer.Serialize(new { fait = disputed, preuves = new[] { new { passage = 3, citation = disputed } } })));
        answers.Enqueue(string.Join('\n',
            JsonSerializer.Serialize(new { n = 1, nature = "exercice", modalite = "affirme", titulaire = "Alix Personnefictive", fonction = Role, organisme = Firm }),
            JsonSerializer.Serialize(new { n = 2, nature = "exercice", modalite = "affirme", titulaire = "Émile Exemple", fonction = "directeur", organisme = "Organisme fictif" })));
        Assert.Equal("review-pending", await HearingReaderTests.DrainEnrichmentAsync(dataSource, config, luna, service, Source));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));
        var approval = await db.QuerySingleAsync<DocumentApproval>("""
            SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256" FROM ingestion.available_document_reading
            """);
        var (attempt, fingerprint) = await db.QuerySingleAsync<(Guid, string)>("""
            SELECT attempt_id, encode(sha256(convert_to(facts::text,'UTF8')), 'hex') FROM knowledge.document_normalized_facts
            WHERE document_id = @DocumentId
            """, approval);
        var manualReview = new DocumentPublication(attempt, fingerprint, appendixUrl + "#toc1@p2", "Alix", "Personnefictive", "hearing_list",
            [new PositionVerification(1, [1, 2], "exercice", Role, Firm, PositionKind: "professional_affiliation")], true, Encoding.UTF8.GetBytes(appendix));
        Assert.Null(await new DocumentAdmission(dataSource).AcceptAsync(approval, manualReview, default));
        config[grant + "PublishFields"] = HearingRelease.DatedAffiliation;
        answers.Enqueue(string.Join('\n',
            JsonSerializer.Serialize(new
            {
                n = 1,
                nature = "exercice",
                titulaire = "Alix Personnefictive",
                prenom = "Alix",
                nom = "Personnefictive",
                fonction = Role,
                organisme = Firm,
                debut = (string?)null,
                fin = (string?)null,
                affirmee = true,
                seule = true,
                passageTitulaire = 2,
                audition = new { texte = Date, valeur = "2025-03-26" },
                passageAudition = 1,
                preuves = new[] { new { passage = 1, citation = Date }, new { passage = 2, citation = Label } }
            }),
            JsonSerializer.Serialize(new
            {
                n = 2,
                nature = "exercice",
                titulaire = "Émile Exemple",
                fonction = "directeur",
                organisme = "Organisme fictif",
                debut = (string?)null,
                fin = (string?)null,
                affirmee = false,
                seule = false,
                preuves = Array.Empty<object>()
            })));
        onAnswer = () => config[grant + "PublishFields"] = null;
        Assert.Equal("review-pending", await HearingReaderTests.DrainEnrichmentAsync(dataSource, config, luna, service, Source));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support"));
        config[grant + "PublishFields"] = HearingRelease.DatedAffiliation;
        Assert.Equal("accepted", await service.EnrichAsync(Source, default));
        Assert.Equal(3, replies.Calls);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE hearing_review_id IS NOT NULL AND withdrawn_at IS NULL"));
        var (batch, revision) = await db.QuerySingleAsync<(Guid, long)>("SELECT id, revision FROM ingestion.batch WHERE source = @Source", new { Source });
        var projection = new IdentityProjection(dataSource);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, Source, revision), default);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT visible FROM knowledge.published_revision WHERE source = @Source AND revision = @revision", new { Source, revision }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position WHERE title = @Role", new { Role }));
        Assert.Equal(new DateTime(2025, 3, 26), await db.ExecuteScalarAsync<DateTime>("SELECT hearing_on::timestamp FROM read_model.hearing"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_observation WHERE effective_from IS NOT NULL OR effective_to IS NOT NULL"));
        Assert.Equal("unchanged", await service.EnrichAsync(Source, default));
        Assert.Equal(3, replies.Calls);
        await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", coverUrl, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
        Assert.Empty(await db.QueryAsync<string>("SELECT title FROM read_model.position"));
        Assert.Equal("unchanged", await service.EnrichAsync(Source, default));
        Assert.Equal(3, replies.Calls);
    }, qualification: false);

    [PostgreSqlFact]
    public Task SenateAnnexKeepsTwoIndependentlyReviewedHoldersUntilWithdrawal() => WithDatabase(async (dataSource, db) =>
    {
        const string coverUrl = "https://www.senat.fr/rap/r24-999/r24-999.html";
        const string path = "/rap/r24-999/r24-9991.html";
        const string appendixUrl = "https://www.senat.fr" + path;
        const string heading = "LISTE DES PERSONNES ENTENDUES";
        const string secondRole = "secrétaire général";
        const string paragraph = Label + ", et M. Émile Exemple, " + secondRole + " du " + Firm + ".";
        var cover = SenateReportDocument(coverUrl, $"<ul><li><a href=\"{path}#toc1\">{heading}</a></li></ul>");
        var appendix = SenateReportDocument(coverUrl, $"<h2><a id=\"toc1\"></a>{heading}</h2><p>{paragraph}</p>");
        using var handler = new DelegatePage(request => new StringContent(request.RequestUri!.AbsoluteUri == coverUrl ? cover : appendix,
            Encoding.UTF8, "text/html"));
        var collector = new SenatHearingObservations(handler, TimeProvider.System);
        var asset = Assert.IsType<HearingAsset>((await collector.ReadManualReportAsync(path, default)).Asset);
        var passage = Assert.Single(asset.Passages);
        Assert.Equal(paragraph, passage.Text);
        Assert.Equal("toc1@p1", passage.Locator);

        var answers = new Queue<string>();
        var replies = new BatchReplies(_ => answers.Dequeue());
        using var responses = new HttpClient(replies);
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var grant = SenateHearingReader.Definition.Authorizations + ":0:";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification",
            [grant + "Id"] = appendixUrl + "|" + passage.Locator,
            [grant + "Sha256"] = asset.Document.Sha256,
            [grant + "Reference"] = "qualification",
            [grant + "Destination"] = luna.Destination,
            [grant + "MayPublish"] = "true",
            [grant + "MayUpload"] = "true",
            [grant + "PublishFields"] = HearingRelease.Affiliation
        }).Build();
        var service = HearingReaderTests.Service(dataSource, config, new AssembleeHearingConnector(handler, TimeProvider.System),
            collector, new DocumentExtraction(dataSource, luna), TimeProvider.System);
        Assert.True(await service.CaptureAsync(Source, asset, "manual_import", default));
        RawCitation[] citations = [new(1, paragraph)];
        NormalizedFact[] facts =
        [
            new(1, "autre", "affirme", "Alix Personnefictive", Role, Firm),
            new(1, "autre", "affirme", "Émile Exemple", secondRole, Firm)
        ];
        PositionReview[] witnesses =
        [
            new(Role, Firm, null, null, true, true, citations, N: 1, Titulaire: "Alix Personnefictive", Nature: "exercice",
                Prenom: "Alix", Nom: "Personnefictive", PassageTitulaire: 1),
            new(secondRole, Firm, null, null, true, true, citations, N: 2, Titulaire: "Émile Exemple", Nature: "exercice",
                Prenom: "Émile", Nom: "Exemple", PassageTitulaire: 1)
        ];
        answers.Enqueue(JsonSerializer.Serialize(new RawFact(paragraph, citations)));
        answers.Enqueue(string.Join('\n', facts.Select(f => JsonSerializer.Serialize(f, JsonSerializerOptions.Web))));
        answers.Enqueue(string.Join('\n', witnesses.Select(w => JsonSerializer.Serialize(w, JsonSerializerOptions.Web))));
        Assert.Equal("accepted", await HearingReaderTests.DrainEnrichmentAsync(dataSource, config, luna, service, Source));
        Assert.Equal(3, replies.Calls);
        var supports = (await db.QueryAsync<(string Key, string Person, string Title, string Organization)>("""
            SELECT external_id, person_key, approved->>'Title', approved->>'Organization' FROM knowledge.document_support
            WHERE hearing_review_id IS NOT NULL AND reviewed_split_reference IS NULL AND withdrawn_at IS NULL ORDER BY ordinal
            """)).ToArray();
        Assert.Equal([Role, secondRole], supports.Select(s => s.Title));
        Assert.All(supports, s => Assert.Equal(Firm, s.Organization));
        Assert.NotEqual(supports[0].Person, supports[1].Person);

        var projection = new IdentityProjection(dataSource);
        var batches = await db.QueryAsync<(Guid Batch, long Revision)>("SELECT id, revision FROM ingestion.batch WHERE source = @Source ORDER BY revision", new { Source });
        foreach (var (batch, revision) in batches)
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, Source, revision), default);
        var positions = (await db.QueryAsync<(string Key, string Title, Guid Person)>("""
            SELECT p.external_id, p.title, p.person_id FROM read_model.position p
            JOIN knowledge.document_support s ON s.external_id = p.external_id ORDER BY s.ordinal
            """)).ToArray();
        Assert.Equal(supports.Select(s => (s.Key, s.Title)), positions.Select(p => (p.Key, p.Title)));
        Assert.NotEqual(positions[0].Person, positions[1].Person);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.position_observation WHERE effective_from IS NOT NULL OR effective_to IS NOT NULL"));
        Assert.False(await service.CaptureAsync(Source, asset, "manual_import", default));
        var previous = DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            version = 1,
            fields = HearingRelease.Affiliation,
            split = (string?)null
        }));
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET outcome = 'unverified', admission_fingerprint = @previous
            WHERE kind = 'document-admission' AND outcome = 'admitted'
            """, new { previous }));
        config[grant + "MayUpload"] = "false";
        Assert.Equal("accepted", await service.EnrichAsync(Source, default));
        Assert.Equal("unchanged", await service.EnrichAsync(Source, default));
        Assert.Equal(3, replies.Calls);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        var store = new SnapshotStore(dataSource);
        await store.WithdrawAsync(Source, "observation", supports[0].Key, default);
        Assert.Equal(supports[1].Key, await db.QuerySingleAsync<string>("SELECT external_id FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(positions[1], await db.QuerySingleAsync<(string, string, Guid)>("SELECT external_id, title, person_id FROM read_model.position"));
        await store.WithdrawAsync(Source, "document", appendixUrl, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
        Assert.Empty(await db.QueryAsync<string>("SELECT title FROM read_model.position"));
        Assert.Equal("unchanged", await service.EnrichAsync(Source, default));
        Assert.Equal(3, replies.Calls);
    }, qualification: false);

    [PostgreSqlFact]
    public Task SenateIntegralPdfReleasesReviewedLine() => WithDatabase(async (dataSource, db) =>
    {
        const string coverUrl = "https://www.senat.fr/rap/r24-999/r24-999.html";
        const string pdfUrl = "https://www.senat.fr/rap/r24-999/r24-9991.pdf";
        var cover = $"""
            <!doctype html><html><head><link rel="canonical" href="{coverUrl}"></head><body>
            <header><h1 class="page-title">Rapport fictif</h1><p>Rapport n° 999 (2024-2025), déposé le <time date="2025-04-05">5 avril 2025</time></p></header>
            <div class="page-content"><section class="section"><nav class="page-pagination"><div class="dropdown-menu">
                <a class="dropdown-item" href="{pdfUrl}">PDF</a></div></nav></section></div></body></html>
            """;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "audition-senat-fictive.pdf"));
        using var factory = new DelegatePage(request =>
        {
            if (request.RequestUri!.AbsoluteUri == coverUrl)
                return new StringContent(cover, Encoding.UTF8, "text/html");
            Assert.Equal(pdfUrl, request.RequestUri.AbsoluteUri);
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new("application/pdf");
            return content;
        });
        var collector = new SenatHearingObservations(factory, TimeProvider.System);
        var asset = Assert.IsType<HearingAsset>((await collector.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(coverUrl)), default)).Asset);
        var line = Assert.Single(asset.Passages);
        Assert.Equal("page=4&line=3", line.Locator);
        Assert.Equal(Label, line.Text);
        var answers = new Queue<string>();
        var replies = new BatchReplies(_ => answers.Dequeue());
        using var responses = new HttpClient(replies);
        var luna = new LunaResponses(responses, "test", "qualification", false);
        var grant = SenateHearingReader.Definition.Authorizations + ":0:";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Canonical:DocumentAnalysis:Region"] = "Global",
            ["Canonical:DocumentAnalysis:ProjectId"] = "qualification",
            [grant + "Id"] = pdfUrl + "|" + line.Locator,
            [grant + "Sha256"] = asset.Document.Sha256,
            [grant + "Reference"] = "qualification",
            [grant + "Destination"] = luna.Destination,
            [grant + "MayPublish"] = "true",
            [grant + "MayUpload"] = "true",
            [grant + "PublishFields"] = HearingRelease.Affiliation
        }).Build();
        var service = HearingReaderTests.Service(dataSource, config, new AssembleeHearingConnector(factory, TimeProvider.System),
            collector, new DocumentExtraction(dataSource, luna), TimeProvider.System);
        Assert.True(await service.CaptureAsync(Source, asset, "manual_import", default));
        answers.Enqueue(JsonSerializer.Serialize(new { fait = Label, preuves = new[] { new { passage = 1, citation = Label } } }));
        answers.Enqueue(JsonSerializer.Serialize(new { n = 1, nature = "exercice", modalite = "affirme", titulaire = "Alix Personnefictive", fonction = Role, organisme = Firm }));
        answers.Enqueue(JsonSerializer.Serialize(new
        {
            n = 1,
            nature = "exercice",
            titulaire = "Alix Personnefictive",
            prenom = "Alix",
            nom = "Personnefictive",
            fonction = Role,
            organisme = Firm,
            debut = (string?)null,
            fin = (string?)null,
            affirmee = true,
            seule = true,
            passageTitulaire = 1,
            preuves = new[] { new { passage = 1, citation = Label } }
        }));
        Assert.Equal("accepted", await HearingReaderTests.DrainEnrichmentAsync(dataSource, config, luna, service, Source));
        Assert.Equal(3, replies.Calls);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_support s JOIN ingestion.document d ON d.id = s.document_id
            WHERE d.url = @pdfUrl AND s.hearing_review_id IS NOT NULL AND s.approved->>'Locator' = 'Liste des personnes entendues · page=4&line=3'
            """, new { pdfUrl }));
        await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", coverUrl, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_support WHERE withdrawn_at IS NULL"));
    }, qualification: false);

    private static string SenateReportDocument(string coverUrl, string body) => $"""
        <!doctype html><html><head><meta charset="utf-8"><link rel="canonical" href="{coverUrl}"></head><body>
        <header><h1 class="page-title">Rapport de qualification</h1>
            <p>Rapport n° 999 (2024-2025), déposé le <time date="2025-04-05">5 avril 2025</time></p></header>
        <div class="page-content"><section class="section">{body}</section></div></body></html>
        """;

    private sealed class DelegatePage(Func<HttpRequestMessage, HttpContent> reply) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = reply(request) });
    }
}
