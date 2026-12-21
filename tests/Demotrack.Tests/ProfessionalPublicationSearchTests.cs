using System.Globalization;
using System.Net;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class ProfessionalPublicationSearchTests
{
    [PostgreSqlFact]
    public Task CatalogueSearchReachesTheFourthAuthorizedArticle() => CatalogueSearchReachesAsync(4);

    [PostgreSqlFact]
    public Task CatalogueSearchReachesTheSeventhAuthorizedArticle() => CatalogueSearchReachesAsync(7);

    private static Task CatalogueSearchReachesAsync(int count) => WithDatabase(async (dataSource, db) =>
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await LeadFixtureAsync(db, today.AddDays(-70).ToDateTime(TimeOnly.MinValue));
        using var pages = new SosPages(today, count);
        var connector = new GroupeSosNewsConnector(pages, TimeProvider.System);
        var config = new ConfigurationManager();
        await AuthorizeAsync(config, connector, pages, count);
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var reply = ProfessionalPublicationTests.ConfirmedAffiliation("Alix Exemple, directrice de Société Exemple.");
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        await using var services = Services(dataSource, config, connector, luna);

        for (var completed = 0; completed + 3 < count; completed += 3)
        {
            Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
            Assert.Equal(Enumerable.Range(1, completed + 3), pages.Visits);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT outcome = 'search-partial' AND next_attempt_at <= statement_timestamp()
                FROM knowledge.enrichment_request WHERE kind = 'groupe-sos-news'
                """));
        }
        Assert.Equal("BatchPending", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(Enumerable.Range(1, count), pages.Visits);
        await BatchReplies.DrainAsync(dataSource, luna, ProfessionalPublication.BatchSource(config, GroupeSosNewsConnector.Source));
        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
            WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL
            """);
        Assert.Equal("accepted", (await ProfessionalPublicationTests.ResumeBatchesAsync(services, GroupeSosNewsConnector.Source, luna))?.Outcome);
        Assert.Equal(3, reply.Calls);
        var batch = await db.QuerySingleAsync<(Guid Id, long Revision)>("""
            SELECT import_id, revision FROM events.event_journal WHERE source = 'groupe-sos-news'
            """);
        await new IdentityProjection(dataSource).ProjectAsync(
            ObservationBatchAccepted.Create(batch.Id, GroupeSosNewsConnector.Source, batch.Revision), default);
        Assert.Equal("directrice", await db.QuerySingleAsync<string>("""
            SELECT title FROM read_model.graph_edge e WHERE source = 'groupe-sos-news' AND fact_kind = 'position'
                AND read_model.ordinary_graph_edge_is_public(e)
            """));
        var reading = await db.QuerySingleAsync<(string Url, string Passage)>("""
            SELECT d.url, r.analysis_input->'Passages'->>0 FROM ingestion.available_document_reading r
            JOIN ingestion.document d USING (id) WHERE r.source = 'groupe-sos-news'
            """);
        Assert.Equal(pages.Entry(count).ArticleUrl.AbsoluteUri, reading.Url);
        Assert.Contains("Alix Exemple, directrice de Société Exemple.", reading.Passage);
        Assert.Equal("publication-pending", await db.QuerySingleAsync<string>("""
            SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'groupe-sos-news'
            """));
        Assert.Equal(count, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.professional_search_progress"));
        var originalDigest = await db.QuerySingleAsync<string>("""
            SELECT document_sha256 FROM knowledge.professional_search_progress WHERE reference = @reference
            """, new { reference = pages.Entry(1).ArticleUrl.AbsoluteUri });

        // A later catalogue refresh has a new reference and a changed card;
        // unchanged recent references never consume the three available visits.
        pages.Articles.Insert(0, 0);
        pages.ChangedCards.Add(1);
        await MakeDueAsync(db);
        await GroupeSosAffiliationEnrichment.EnrichAsync(services, default);
        Assert.Equal(Enumerable.Range(1, count).Concat([0, 1]), pages.Visits);
        Assert.NotEqual(originalDigest, await db.QuerySingleAsync<string>("""
            SELECT document_sha256 FROM knowledge.professional_search_progress WHERE reference = @reference
            """, new { reference = pages.Entry(1).ArticleUrl.AbsoluteUri }));
        Assert.Single(await db.QueryAsync("SELECT * FROM ingestion.available_document_reading WHERE source = 'groupe-sos-news'"));
        Assert.Equal(3, reply.Calls);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
    });

    [PostgreSqlFact]
    public Task InterruptedCatalogueSearchResumesAndChangedLeadStartsANewTraversal() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await LeadFixtureAsync(db, today.AddDays(-70).ToDateTime(TimeOnly.MinValue));
        using var pages = new SosPages(today, 7);
        var connector = new GroupeSosNewsConnector(pages, TimeProvider.System);
        using var stopping = new CancellationTokenSource();
        pages.BeforeArticle = number =>
        {
            if (number == 3)
                stopping.Cancel();
        };
        await using (var services = Services(dataSource, connector: connector))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GroupeSosAffiliationEnrichment.EnrichAsync(services, stopping.Token));
        Assert.Equal(new[] { 1, 2, 3 }, pages.Visits);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.professional_search_progress"));

        // Recover the expired lease with a new service provider. Two completed
        // captures survive the interrupted third article and a catalogue insertion.
        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET lease_expires_at = statement_timestamp() - interval '1 second'
            WHERE kind = 'groupe-sos-news'
            """);
        pages.BeforeArticle = null;
        pages.Articles.Insert(0, 0);
        await using var restarted = Services(dataSource, connector: connector);
        Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(restarted, default));
        Assert.Equal(new[] { 1, 2, 3, 0, 3, 4 }, pages.Visits);
        Assert.Equal(5, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.professional_search_progress"));

        await db.ExecuteAsync("UPDATE knowledge.qualification_publication_lead SET proofs = ARRAY[1,3]::bigint[]");
        Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(restarted, default));
        Assert.Equal(new[] { 1, 2, 3, 0, 3, 4, 0, 1, 2 }, pages.Visits);
        Assert.Equal(3, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.professional_search_progress WHERE documentary_generation = 1
            """));
        Assert.Equal(5, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE source = 'groupe-sos-news'"));
    });

    [PostgreSqlFact]
    public Task CatalogueFailuresDoNotConsumeLaterCandidatesOrBlockOtherSources() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await LeadFixtureAsync(db, today.AddDays(-70).ToDateTime(TimeOnly.MinValue));
        using var pages = new SosPages(today, 7);
        var connector = new GroupeSosNewsConnector(pages, TimeProvider.System);
        await using var services = Services(dataSource, connector: connector);
        pages.Status = number => number == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK;
        Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(new[] { 1, 2, 3 }, pages.Visits);
        pages.Status = number => number == 4 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK;
        Assert.Equal("rate-limited", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal("rate-limited", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(new[] { 1, 2, 3, 4 }, pages.Visits);
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, EmployerAffiliationConnector.Source,
            (_, _) => Task.FromResult("no-documentary-claim"), default, requiresWebsite: true));

        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = statement_timestamp() - interval '1 second'
                WHERE provider = 'groupe-sos-news'
            """);
        await MakeDueAsync(db);
        pages.Status = null;
        Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal("incomplete-search", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(new[] { 1, 2, 3, 4, 4, 5, 6, 7 }, pages.Visits);

        await db.ExecuteAsync("""
            UPDATE knowledge.professional_search_progress SET checked_at = statement_timestamp() - interval '8 days'
            WHERE outcome = 'incomplete-search'
            """);
        await MakeDueAsync(db);
        Assert.Equal("transfer-pending", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(new[] { 1, 2, 3, 4, 4, 5, 6, 7, 1 }, pages.Visits);
    });

    [PostgreSqlFact]
    public Task StockWithdrawalReopensTheAffectedLeadWithItsCompatibleProgress() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await LeadFixtureAsync(db, today.AddDays(-70).ToDateTime(TimeOnly.MinValue));
        using var pages = new SosPages(today, 7);
        var connector = new GroupeSosNewsConnector(pages, TimeProvider.System);
        var config = new ConfigurationManager();
        await AuthorizeAsync(config, connector, pages, 2);
        await using var services = Services(dataSource, config, connector);
        Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(new[] { 1, 2, 3 }, pages.Visits);

        await db.ExecuteAsync("""
            INSERT INTO knowledge.qualification_publication_lead
                (request_key,siren,employer_name,website_origin,given_name,family_name,after_on,document_id,proofs)
            SELECT 'other',siren,employer_name,website_origin,'Camille',family_name,after_on,document_id,proofs
            FROM knowledge.qualification_publication_lead WHERE request_key = 'fixture';
            INSERT INTO knowledge.qualification_publication_evidence (request_key, source)
            VALUES ('fixture','groupe-sos-news'),('other','employer-affiliation');
            """);
        await GroupeSosAffiliationEnrichment.EnrichAsync(services, default);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.enrichment_request WHERE kind = 'groupe-sos-news' AND outcome = 'documented'
            """));
        Assert.Equal(new[] { 1, 2, 3 }, pages.Visits);
        await new SnapshotStore(dataSource).WithdrawAsync(GroupeSosNewsConnector.Source, "document", pages.Entry(2).ArticleUrl.AbsoluteUri, default);
        await db.ExecuteAsync("DELETE FROM knowledge.qualification_publication_evidence WHERE request_key = 'fixture'");
        Assert.Equal("search-partial", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal("transfer-pending", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal(Enumerable.Range(1, 7), pages.Visits);
        Assert.Equal("documented", await db.QuerySingleAsync<string>("""
            SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'groupe-sos-news' AND request_key = 'other'
            """));
        Assert.Empty(await db.QueryAsync("SELECT * FROM ingestion.available_document_reading WHERE source = 'groupe-sos-news'"));
        Assert.Equal(7, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.professional_search_progress"));
    });

    [PostgreSqlFact]
    public Task ChangedLeadAndWithdrawnEvidenceReopenOnlyTheRelevantWork() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateTime.UtcNow.Date;
        await LeadFixtureAsync(db, today.AddDays(-70));
        await using var services = Services(dataSource);
        const string employer = EmployerAffiliationConnector.Source;
        const string catalogue = GroupeSosNewsConnector.Source;
        Assert.Equal("lead-unavailable", await ProfessionalAffiliationSearch.RunAsync(services, employer, async (lead, eligible, token) =>
        {
            Assert.Equal("fixture", lead.RequestKey);
            Assert.True(await eligible(token));
            // Same search text and request key, but a different underlying attestation.
            await db.ExecuteAsync("UPDATE knowledge.qualification_publication_lead SET proofs = ARRAY[1,3]::bigint[]");
            Assert.False(await eligible(token));
            return "no-documentary-claim";
        }, default, requiresWebsite: true));
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, employer,
            (_, _) => Task.FromResult("no-documentary-claim"), default, requiresWebsite: true));
        Assert.Equal(1, await db.ExecuteScalarAsync<long>("SELECT documentary_generation FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));

        await db.ExecuteAsync("INSERT INTO knowledge.qualification_publication_evidence (request_key, source) VALUES ('fixture', @catalogue)", new { catalogue });
        Assert.Equal("waiting", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => throw new InvalidOperationException("Dossier déjà documenté"), default));
        Assert.Equal("documented", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        await db.ExecuteAsync("DELETE FROM knowledge.qualification_publication_evidence");
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => Task.FromResult("no-documentary-claim"), default));

        var blockedUntil = DateTimeOffset.UtcNow.AddHours(1);
        Assert.Equal("rate-limited", await ProfessionalAffiliationSearch.RunAsync(services, catalogue,
            (_, _) => throw new PublicationRateLimitedException(blockedUntil), default));
        Assert.Equal("rate-limited", (await ProfessionalPublicationWindows.ImportAsync(services, catalogue, "auto",
            (_, _, _) => throw new InvalidOperationException("Collection pendant la pause fournisseur"), default))?.Outcome);
        Assert.Equal("no-documentary-claim", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        await db.ExecuteAsync("DELETE FROM knowledge.qualification_publication_lead");
        Assert.Equal("waiting", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => throw new InvalidOperationException("Dossier disparu"), default));
        Assert.Equal("lead-unavailable", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        await InsertLeadAsync(db, today.AddDays(-70));
        Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, employer, (_, _) => Task.FromResult("no-documentary-claim"), default));
    });

    [PostgreSqlFact]
    public Task ArchiveFillsCalendarGapsAroundAnIsolatedDeferredDay() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await LeadFixtureAsync(db, today.AddDays(-80).ToDateTime(TimeOnly.MinValue));
        await using var services = Services(dataSource);
        const string source = FranceInvestStudiesConnector.Source;
        await db.ExecuteAsync("""
            INSERT INTO ingestion.professional_publication_window(source, starts_on, ends_on, complete, attempts)
            VALUES (@source, @today::date - 40, @today::date - 35, true, 0),
                ('groupe-sos-news', @today::date - 34, @today::date - 31, true, 0),
                (@source, @today::date - 33, @today::date - 33, false, 2)
            """, new { source, today = today.ToDateTime(TimeOnly.MinValue) });
        await CollectAsync(-32, -31);
        await CollectAsync(-34, -34);
        await CollectAsync(-71, -41);
        await CollectAsync(-79, -72);
        Assert.Equal("partial", (await ProfessionalPublicationWindows.ImportAsync(services, source, "archive",
            (_, _, _) => throw new InvalidOperationException("Le jour isolé est encore en pause"), default))?.Outcome);
        await db.ExecuteAsync("UPDATE ingestion.professional_publication_window SET checked_at = statement_timestamp() - interval '20 minutes' WHERE NOT complete");
        await CollectAsync(-33, -33);
        Assert.Equal("archive-complete", (await ProfessionalPublicationWindows.ImportAsync(services, source, "archive",
            (_, _, _) => throw new InvalidOperationException("Calendrier complet"), default))?.Outcome);

        async Task CollectAsync(int first, int last)
        {
            var result = await ProfessionalPublicationWindows.ImportAsync(services, source, "archive", (from, through, _) =>
            {
                Assert.Equal((today.AddDays(first), today.AddDays(last)), (from, through));
                return Task.FromResult(true);
            }, default);
            Assert.Equal("catalogue-collected", result?.Outcome);
        }
    });

    [PostgreSqlFact]
    public Task AuthorizedCapturesAwaitingReadingDoNotBlockCollectionOrOtherCaptures() => WithDatabase(async (dataSource, db) =>
    {
        var today = DateTime.UtcNow.Date;
        await LeadFixtureAsync(db, today.AddDays(-70));
        var config = new ConfigurationManager();
        await using var services = Services(dataSource, config);
        const string employer = EmployerAffiliationConnector.Source;
        const string catalogue = GroupeSosNewsConnector.Source;
        const string studies = FranceInvestStudiesConnector.Source;
        var grants = 0;

        foreach (var source in new[] { employer, catalogue })
        {
            await CaptureAsync(source);
            Assert.Equal("no-documentary-claim", await ProfessionalAffiliationSearch.RunAsync(services, source,
                (_, _) => Task.FromResult("no-documentary-claim"), default));
        }
        await CaptureAsync(catalogue);
        Assert.Equal("transfer-pending", (await ProfessionalPublicationWindows.ImportAsync(services, catalogue, "auto",
            (_, _, _) => Task.FromResult(true), default))?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.professional_publication_window WHERE source = @catalogue AND complete)", new { catalogue }));

        for (var i = 0; i < 21; i++)
            await CaptureAsync(studies);
        var job = EnrichmentCatalog.Publication(ProfessionalPublisher.BuiltIn.Single(p => p.Source == studies));
        Assert.Equal("transfer-pending", await job.Run(services, default));
        Assert.Equal(20, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.enrichment_request q JOIN ingestion.document d ON d.id = q.input_revision
            WHERE d.source = @studies AND q.kind = 'document-admission' AND q.outcome = 'transfer-pending'
                AND q.next_attempt_at > statement_timestamp()
            """, new { studies }));

        // Even when the next scheduled cycle is later than the retry delay, the oldest
        // unserved capture must precede the twenty captures already tried.
        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request q SET next_attempt_at = (
                SELECT min(other.next_attempt_at) + interval '1 millisecond'
                FROM knowledge.enrichment_request other JOIN ingestion.document capture ON capture.id = other.input_revision
                WHERE capture.source = @studies AND other.kind = 'document-admission' AND other.outcome IS NULL)
            FROM ingestion.document d WHERE d.id = q.input_revision AND d.source = @studies
                AND q.kind = 'document-admission' AND q.outcome = 'transfer-pending'
            """, new { studies });
        Assert.Equal("transfer-pending", await job.Run(services, default));
        Assert.Equal(21, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.enrichment_request q JOIN ingestion.document d ON d.id = q.input_revision
            WHERE d.source = @studies AND q.kind = 'document-facts' AND q.outcome = 'transfer-pending'
            """, new { studies }));
        Assert.Equal("transfer-pending", (await ProfessionalPublicationWindows.ImportAsync(services, studies, "auto",
            (_, _, _) => Task.FromResult(true), default))?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.professional_publication_window WHERE source = @studies AND complete)", new { studies }));

        await db.ExecuteAsync("INSERT INTO knowledge.qualification_publication_evidence (request_key, source) VALUES ('fixture', @catalogue)", new { catalogue });
        await CaptureAsync(employer);
        await ProfessionalAffiliationSearch.RunAsync(services, employer,
            (_, _) => throw new InvalidOperationException("Dossier déjà documenté"), default, requiresWebsite: true);
        Assert.Equal("documented", await db.ExecuteScalarAsync<string>("SELECT outcome FROM knowledge.enrichment_request WHERE kind = @employer", new { employer }));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));

        async Task CaptureAsync(string source)
        {
            var externalId = $"fixture-{grants}";
            var url = $"https://example.test/{externalId}";
            var passage = $"Publication fictive {grants}";
            var digest = DocumentExtraction.Digest(passage);
            var grant = ProfessionalPublication.Authorizations + $":{grants++}:";
            config[grant + "Id"] = source + ":" + externalId;
            config[grant + "Sha256"] = digest;
            config[grant + "Reference"] = "fixture-rights";
            config[grant + "MayPublish"] = "true";
            config[grant + "Destination"] = DocumentExtraction.Digest("Global:qualification");
            var document = new SourceDocument("fixture-edition", "Éditeur", "Publication", externalId, url,
                "Publication fictive", "2026-03-20T00:00:00Z", "2026-03-18", "fixture", "Test", digest);
            Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source,
                new(document, [passage], ["paragraphe 1"], [url]), default));
        }
    });

    private static ServiceProvider Services(NpgsqlDataSource dataSource, IConfiguration? config = null,
        GroupeSosNewsConnector? connector = null, LunaResponses? luna = null)
    {
        var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton<IConfiguration>(config ?? new ConfigurationManager()).AddSingleton(TimeProvider.System)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == GroupeSosNewsConnector.Source))
            .AddSingleton(new DocumentExtraction(dataSource, luna));
        if (connector is not null)
            services.AddSingleton(connector);
        return services.BuildServiceProvider();
    }

    private static Task MakeDueAsync(NpgsqlConnection db) => db.ExecuteAsync("""
        UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
        WHERE kind = 'groupe-sos-news'
        """);

    private static async Task AuthorizeAsync(ConfigurationManager config, GroupeSosNewsConnector connector, SosPages pages, int number)
    {
        pages.Attestation = number;
        var document = (await connector.ReadArticleAsync(pages.Entry(number), default)).Document;
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = GroupeSosNewsConnector.Source + ":" + document.ExternalId;
        config[grant + "Sha256"] = document.Sha256;
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        config[grant + "Destination"] = DocumentExtraction.Digest("Global:qualification");
        pages.Visits.Clear();
    }

    private sealed class SosPages(DateOnly today, int count) : HttpMessageHandler, IHttpClientFactory
    {
        private const string Employer = "Société Exemple";
        internal List<int> Articles { get; } = [.. Enumerable.Range(1, count)];
        internal List<int> Visits { get; } = [];
        internal HashSet<int> ChangedCards { get; } = [];
        internal int? Attestation { get; set; }
        internal Func<int, HttpStatusCode>? Status { get; set; }
        internal Action<int>? BeforeArticle { get; set; }

        internal GroupeSosCatalogueEntry Entry(int number) => new(today.AddDays(-number), Employer,
            new Uri($"https://www.groupe-sos.org/actualites/article-{number}/"), ChangedCards.Contains(number) ? "Communiqué corrigé" : "");

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            var status = HttpStatusCode.OK;
            string body;
            if (uri.AbsolutePath == "/actus/")
            {
                var cards = Articles.Select((number, index) =>
                {
                    var entry = Entry(number);
                    return $"""
                        <div class="item elem-{index + 1}"><div class="item_actus_content_outer">
                        <p class="small">{Date(number)}</p><h3>{Employer}</h3>
                        <div class="item_actus_content">{entry.Teaser}</div>
                        <a class="readmorebutton" href="{entry.ArticleUrl}">Lire</a>
                        </div></div>
                        """;
                });
                body = $"""
                    <div class="block_categorygrid"><div id="grid_test" class="flexible_section_content">{string.Concat(cards)}</div>
                    <div class="paginationholder paginationholder_test"></div></div>
                    """;
            }
            else
            {
                var number = int.Parse(uri.Segments[^1].TrimEnd('/').Split('-')[1]);
                Visits.Add(number);
                BeforeArticle?.Invoke(number);
                token.ThrowIfCancellationRequested();
                status = Status?.Invoke(number) ?? HttpStatusCode.OK;
                var text = number == Attestation ? "Alix Exemple, directrice de Société Exemple." : "Nouvelle activité de Société Exemple.";
                if (ChangedCards.Contains(number))
                    text += " Communiqué corrigé.";
                body = $"""
                    <div id="single_post"><div class="block_innertemplate">
                    <div id="actus_tetiere"><h1>{Employer}</h1></div>
                    <div id="actusdetail"><h4 class="actus_liste_elem_cont_date">{Date(number)} • Actualité</h4>
                    <div class="actualites_content"><p>{text} Publication {number}.</p></div>
                    </div></div></div>
                    """;
            }
            return Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent($"""<!doctype html><html><head><link rel="canonical" href="{uri}"></head><body>{body}<footer id="footer"></footer></body></html>""",
                    Encoding.UTF8, "text/html")
            });
        }

        private string Date(int number) => today.AddDays(-number).ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("fr-FR"));
    }

    // Exercise the scheduler against live SQL views without constructing an unrelated registry/career dataset.
    private static async Task LeadFixtureAsync(NpgsqlConnection db, DateTime after)
    {
        await db.ExecuteAsync("""
            CREATE TABLE knowledge.qualification_publication_lead AS SELECT * FROM knowledge.professional_publication_lead WITH NO DATA;
            CREATE OR REPLACE VIEW knowledge.professional_publication_lead AS SELECT * FROM knowledge.qualification_publication_lead;
            CREATE TABLE knowledge.qualification_publication_evidence AS SELECT * FROM knowledge.professional_publication_evidence WITH NO DATA;
            CREATE OR REPLACE VIEW knowledge.professional_publication_evidence AS SELECT * FROM knowledge.qualification_publication_evidence;
            CREATE OR REPLACE VIEW knowledge.professional_publication_stock AS
                SELECT DISTINCT request_key FROM knowledge.qualification_publication_evidence;
            """);
        await InsertLeadAsync(db, after);
    }

    private static Task InsertLeadAsync(NpgsqlConnection db, DateTime after) => db.ExecuteAsync("""
        INSERT INTO knowledge.qualification_publication_lead (request_key,siren,employer_name,website_origin,given_name,family_name,after_on,document_id,proofs)
        VALUES ('fixture','123456789','Société Exemple','https://example.test/','Alix','Exemple',@after::date,1,ARRAY[1,2]::bigint[])
        """, new { after });
}
