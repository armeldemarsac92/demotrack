using System.Text.Json;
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

public sealed class ProfessionalPublicationTests
{
    [Fact]
    public void PublicationWindowAndCatalogueSearchAreBounded()
    {
        var today = new DateOnly(2026, 12, 20);
        Assert.Equal((new DateOnly(2026, 11, 20), today), ProfessionalPublicationWindows.Parse("auto", today));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProfessionalPublicationWindows.Parse("2026-11-19..2026-12-20", today));
        var entries = Enumerable.Range(0, 5).Select(i => new GroupeSosCatalogueEntry(today.AddDays(-i), "Société Exemple",
            new Uri($"https://www.groupe-sos.org/actualites/article-{i}/")))
            .Append(new(today, "Société ExemplePlus", new("https://www.groupe-sos.org/actualites/autre/")));
        var selected = GroupeSosAffiliationEnrichment.SelectCandidates(entries, "Société Exemple", null, today.AddDays(-5));
        Assert.Equal(5, selected.Length);
        Assert.All(selected, entry => Assert.Equal("Société Exemple", entry.Title));
        foreach (var source in new[] { GroupeSosNewsPublication.Source, FranceInvestPublication.Source })
        {
            var adapter = SourceCatalog.Get(source);
            Assert.True(SourceCatalog.SupportsImport(source));
            Assert.NotNull(adapter.Collect);
            Assert.True(adapter.AcceptsArchive);
            Assert.True(adapter.ImportSucceeded!("catalogue-current"));
            Assert.False(adapter.ImportSucceeded("partial"));
            Assert.True(adapter.ValidArchive!("archive"));
            Assert.False(adapter.ValidArchive!("not-a-window"));
            Assert.NotNull(EnrichmentCatalog.Find(source));
        }
        Assert.NotNull(EnrichmentCatalog.Find(EmployerAffiliationEnrichment.Source));
    }

    [PostgreSqlFact]
    public Task WithdrawingTheDigestBeforeCapturePreventsStorageOfTheAuthorizedPages() => WithDatabase(async (dataSource, db) =>
    {
        const string source = FranceInvestStudiesConnector.Source;
        var digest = DocumentExtraction.Digest("édition retirée");
        var config = new ConfigurationManager();
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = source + ":page-1";
        config[grant + "Sha256"] = digest;
        config[grant + "Destination"] = DocumentExtraction.Digest("destination");
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "true";
        await using var services = new ServiceCollection().AddSingleton(dataSource).AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", digest, default);
        var document = new SourceDocument("edition", "France Invest", "Études", "page-1",
            "https://www.franceinvest.eu/etude.pdf#page=1", "Étude", "2026-03-20T00:00:00Z", "2026-03-18", "étude.pdf", "Test", digest);
        Assert.Equal("withdrawn", await ProfessionalPublication.CaptureAsync(services, source,
            new(document, ["Texte retiré"], ["Page 1"], []), default));
        Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.document WHERE analysis_input IS NOT NULL)"));
    });

    [PostgreSqlFact]
    public Task AuthorizedPublicationUsesIndependentReadingOfOriginalPassages() => CheckIndependentReadingAsync(false);

    [PostgreSqlFact]
    public Task AWithdrawnObservationCannotLeaveAnUnpublishedBatchAtTheNextRevision() => CheckIndependentReadingAsync(true);

    private static Task CheckIndependentReadingAsync(bool prewithdrawn) => WithDatabase(async (dataSource, db) =>
    {
        const string source = FranceInvestStudiesConnector.Source;
        const string text = "Alix Exemple, directrice de Société Exemple.";
        const string externalId = "fixture-auto:page:2";
        const string url = "https://www.franceinvest.eu/wp-content/uploads/2026/12/test-auto.pdf#page=2";
        var digest = DocumentExtraction.Digest(text);
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = source + ":" + externalId;
        config[grant + "Sha256"] = digest;
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        var reply = ConfirmedAffiliation(text);
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        config[grant + "Destination"] = luna.Destination;
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == source))
            .AddSingleton<IConfiguration>(config).AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var document = new SourceDocument("fixture-edition", "France Invest", "Études", externalId, url,
            "Étude fictive", "2026-12-20T00:00:00Z", "2026-12-01", "test-auto.pdf", "Droits réservés", digest);
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source, new(document, [text], ["Page PDF 2"], [url]), default));
        if (prewithdrawn)
            await new SnapshotStore(dataSource).WithdrawAsync(source, "observation", externalId, default);
        var admitted = await ResumeBatchesAsync(services, source, luna);
        if (prewithdrawn)
        {
            Assert.Empty(await db.QueryAsync("SELECT id FROM ingestion.batch WHERE source = @source", new { source }));
            Assert.Empty(await db.QueryAsync("SELECT scope FROM ingestion.source_scope WHERE source = @source", new { source }));
            return;
        }
        Assert.Equal("accepted", admitted?.Outcome);
        Assert.Equal(3, admitted?.Observations);
        Assert.Equal(3, reply.Calls);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_analysis_attempt
            WHERE contract_version = 'verified-decisions-v1' AND raw_attempt_id IS NULL
                AND request_json::jsonb->>'instructions' LIKE '%fonctions professionnelles%'
                AND (request_json::jsonb->>'input')::jsonb->'proposition' =
                    '{"nature":"affiliation-professionnelle","titulaire":"Alix Exemple","passage":1}'::jsonb
            """));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM knowledge.document_analysis_binding WHERE admitted_batch_id = @BatchId
            """, new { admitted!.BatchId }));
        // A second executor may already have selected this job when the first one commits.
        await db.ExecuteAsync("""
            UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
            WHERE kind = 'document-admission' AND outcome = 'admitted'
            """);
        await ProfessionalPublication.ResumeAsync(services, source, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        Assert.Null(await ProfessionalPublication.ResumeAsync(services, source, default));
        Assert.Equal(3, reply.Calls);
        Assert.Equal(1, await db.ExecuteAsync("""
            UPDATE knowledge.document_analysis_binding b SET withdrawn_at = statement_timestamp()
            FROM knowledge.document_analysis_attempt a WHERE a.id = b.attempt_id AND a.contract_version = 'raw-facts-v1'
            """));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.public_observation"));
    });

    [PostgreSqlFact]
    public Task ReviewedPublicationUsesTheDatedArticleAndCannotInferEmploymentDates() => WithDatabase(async (dataSource, db) =>
    {
        const string source = GroupeSosNewsConnector.Source;
        const string url = "https://www.groupe-sos.org/actualites/fixture/";
        const string text = "Alix Exemple, directrice de Société Exemple.";
        var digest = DocumentExtraction.Digest(text);
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = source + ":/actualites/fixture/";
        config[grant + "Sha256"] = digest;
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "MayPublish"] = "false";
        config[grant + "MayUpload"] = "true";
        var reply = new BatchReplies(JsonSerializer.Serialize(new RawFact("attribution", [new(1, text)])),
            JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", "Alix Exemple", "directrice", "Société Exemple"), JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new DecisionReview("Alix Exemple", "confirmed", [new(1, text)], 1,
                Objet: "directrice", Portee: "Société Exemple", Prenom: "Alix", Nom: "Exemple"), JsonSerializerOptions.Web));
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        config[grant + "Destination"] = luna.Destination;
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == source))
            .AddSingleton<IConfiguration>(config).AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var document = new SourceDocument("fixture-edition", "Groupe SOS", "Actualités", "/actualites/fixture/", url,
            "Article fictif", "2026-12-20T00:00:00Z", "2026-12-01", "fixture", "Droits réservés", digest);
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source, new(document, [text], ["paragraphe 1"], [url]), default));
        Assert.Equal("publication-pending", (await ResumeBatchesAsync(services, source, luna))?.Outcome);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        var answer = await db.QuerySingleAsync<(Guid Attempt, string Facts)>("SELECT attempt_id,facts::text FROM knowledge.document_normalized_facts");
        config[grant + "MayPublish"] = "true";
        var review = ProfessionalPublication.Reviews + ":0:";
        config[review + "Id"] = config[grant + "Id"];
        config[review + "Sha256"] = digest;
        config[review + "Reference"] = "fixture-rights";
        config[review + "Review"] = JsonSerializer.Serialize(new ProfessionalPublication.Review(answer.Attempt,
            DocumentExtraction.Digest(answer.Facts), [new("Alix", "Exemple", [new(1, [1], "exercice", "directrice", "Société Exemple")])],
            Complete: true), JsonSerializerOptions.Web);
        var admitted = await ResumeBatchesAsync(services, source, luna);
        Assert.Equal("accepted", admitted?.Outcome);
        Assert.Equal(3, admitted?.Observations);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM ingestion.position_observation p JOIN ingestion.observation o ON o.id = p.observation_id
            JOIN ingestion.observation_document linked ON linked.observation_id = o.id JOIN ingestion.document proof ON proof.id = linked.document_id
            WHERE p.effective_from IS NULL AND p.effective_to IS NULL AND o.observed_on = DATE '2026-12-01' AND proof.url = @url
            """, new { url }));
        var message = ObservationBatchAccepted.Create(admitted!.BatchId!.Value, source, admitted.Revision);
        var projection = new IdentityProjection(dataSource);
        await projection.ProjectAsync(message, default);
        await projection.ProjectAsync(message, default);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.consumer_receipts WHERE event_id = @EventId", new { message.EventId }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.published_identity WHERE kind='person'"));
        Assert.Null(await ProfessionalPublication.ResumeAsync(services, source, default));
        Assert.Equal(3, reply.Calls);
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", url, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.public_observation"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.published_identity WHERE kind='person'"));
    });

    [PostgreSqlFact]
    public Task LateDatedEditionKeepsItsOwnProofAndWithdrawalDoesNotInvalidateItsSibling() => WithDatabase(async (dataSource, db) =>
    {
        const string source = FranceInvestStudiesConnector.Source;
        const string url = "https://www.franceinvest.eu/etude.pdf";
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        string[] Review(string role)
        {
            var text = $"Alix Exemple, {role} de Société Exemple.";
            return [
                JsonSerializer.Serialize(new RawFact("attribution", [new(1, text)])),
                JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", "Alix Exemple", role, "Société Exemple"), JsonSerializerOptions.Web),
                JsonSerializer.Serialize(new DecisionReview("Alix Exemple", "confirmed", [new(1, text)], 1,
                    Objet: role, Portee: "Société Exemple", Prenom: "Alix", Nom: "Exemple"), JsonSerializerOptions.Web)
            ];
        }
        var reply = new BatchReplies([.. Review("directrice"), .. Review("financière")]);
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton(ProfessionalPublisher.BuiltIn.Single(p => p.Source == source))
            .AddSingleton<IConfiguration>(config).AddSingleton(new DocumentExtraction(dataSource, luna)).BuildServiceProvider();
        var projection = new IdentityProjection(dataSource);
        async Task Issue(string role, int year)
        {
            var text = $"Alix Exemple, {role} de Société Exemple.";
            var digest = DocumentExtraction.Digest(text);
            var grant = ProfessionalPublication.Authorizations + ":" + year + ":";
            config[grant + "Id"] = source + ":etude";
            config[grant + "Sha256"] = digest;
            config[grant + "Reference"] = "fixture-rights";
            config[grant + "MayPublish"] = "true";
            config[grant + "MayUpload"] = "true";
            config[grant + "Destination"] = luna.Destination;
            var document = new SourceDocument("edition", "France Invest", "Études", "etude", url + "#page=1", "Étude",
                $"{year}-11-22T00:00:00Z", $"{year}-11-01", "etude.pdf", "Test", digest);
            var piece = new ProfessionalPublication.Piece(document, [text], ["Page PDF 1"], [url, "edition-" + year]);
            Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
            var admitted = await ResumeBatchesAsync(services, source, luna);
            Assert.Equal("accepted", admitted?.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(admitted!.BatchId!.Value, source, admitted.Revision), default);
        }

        await Issue("directrice", 2026);
        await Issue("financière", 2025);
        const string roles = """
            SELECT p.title FROM read_model.position p JOIN ingestion.public_observation o ON o.id = p.observation_id
            JOIN ingestion.observation_document l ON l.observation_id = o.id JOIN ingestion.document d ON d.id = l.document_id
            WHERE o.observed_on = d.published_on AND p.effective_from IS NULL AND p.effective_to IS NULL
            ORDER BY o.observed_on
            """;
        Assert.Equal(["financière", "directrice"], (await db.QueryAsync<string>(roles)).ToArray());
        var store = new SnapshotStore(dataSource);
        await store.WithdrawAsync(source, "document", "edition-2026", default);
        await projection.RebuildAsync(source, default);
        Assert.Equal("financière", await db.QuerySingleAsync<string>(roles));
        await store.WithdrawAsync(source, "document", url, default);
        Assert.Empty(await db.QueryAsync<string>(roles));
        Assert.Equal(6, reply.Calls);
    });

    [PostgreSqlFact]
    public Task ANewPublisherCanCorroborateAPlanWithoutInferringItsTitleOrDuration() =>
        CheckCareerAsync(verifiedSite: false);

    [PostgreSqlFact]
    public Task EmployerProfileRequiresAnIndependentPublisherAndLosesSupportWithItsLegalNotice() =>
        CheckCareerAsync(verifiedSite: true);

    [PostgreSqlFact]
    public Task EmployerProfileAndLegalNoticeHaveIndependentTransferRights() =>
        CheckCareerAsync(verifiedSite: true, independentTransfers: true);

    private static Task CheckCareerAsync(bool verifiedSite, bool independentTransfers = false) => WithDatabase(async (dataSource, db) =>
    {
        await DatedMandateTests.PublishCareerPlanAsync(dataSource, db);
        const string lead = "SELECT DISTINCT request_key FROM knowledge.professional_publication_lead";
        Assert.Empty(await db.QueryAsync<string>(lead));
        var store = new SnapshotStore(dataSource);
        await store.WithdrawAsync("lobbying", "observation", "lobbying:org:SIREN:987654324", default);
        var request = await db.QuerySingleAsync<string>(lead);

        var publisher = verifiedSite
            ? ProfessionalPublisher.BuiltIn.Single(p => p.Source == EmployerAffiliationConnector.Source)
            : new ProfessionalPublisher("fixture-journal", _ => { }, ProfessionalPublication.Attribution.Dated);
        var source = publisher.Source;
        const string employer = "Atelier des Rivages";
        const string legal = "Éditeur du site Atelier des Rivages, SIREN 123456782.";
        const string legalUrl = "https://atelier.example.test/legal";
        var url = verifiedSite ? "https://atelier.example.test/equipe" : "https://revue.example.test/publications";
        var organization = verifiedSite ? null : employer;
        var text = verifiedSite ? "Camille Robin, directrice." : "Camille Robin, directrice de Atelier des Rivages.";
        string[] Reading(string quote, NormalizedFact proposal, DecisionReview review) =>
        [
            JsonSerializer.Serialize(new RawFact("attribution", [new(1, quote)])),
            JsonSerializer.Serialize(proposal, JsonSerializerOptions.Web),
            JsonSerializer.Serialize(review, JsonSerializerOptions.Web)
        ];
        var answers = new Dictionary<string, string[]>
        {
            [text] = Reading(text, new(1, "exercice", "affirme", "Camille Robin", "directrice", organization),
                new("Camille Robin", "confirmed", [new(1, text)], 1,
                    Objet: "directrice", Portee: organization, Prenom: "Camille", Nom: "Robin"))
        };
        if (verifiedSite)
            answers[legal] = Reading(legal, new(1, "autre", "affirme", null, null, employer),
                new(employer, "confirmed", [new(1, legal)], 1, Objet: "123456782"));
        var reply = new BatchReplies(body =>
        {
            var input = JsonElement.Parse(body.GetProperty("input").GetString()!);
            if (input.ValueKind == JsonValueKind.Object)
                return answers[input.GetProperty("passages")[0].GetString()!][2];
            return input[0].TryGetProperty("citations", out var citations)
                ? answers[citations[0].GetString()!][1]
                : answers[input[0].GetProperty("texte").GetString()!][0];
        });
        using var http = new HttpClient(reply);
        var luna = new LunaResponses(http, "test", "qualification", false);
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        var registrations = new ServiceCollection().AddSingleton(dataSource).AddSingleton<IConfiguration>(config)
            .AddSingleton(new DocumentExtraction(dataSource, luna));
        SourceCatalog.Publication(publisher).Register(registrations);
        await using var services = registrations.BuildServiceProvider();
        async Task Capture(string key, string uri, string passage, bool issuer, string[] aliases)
        {
            var digest = DocumentExtraction.Digest(passage);
            var document = new SourceDocument("edition", "Éditeur indépendant", "Publication", key, uri, key,
                "2026-03-20T00:00:00Z", verifiedSite ? null : "2026-03-18", "fixture", "Test", digest);
            var piece = new ProfessionalPublication.Piece(document, [passage], ["paragraphe 1"], aliases, issuer,
                verifiedSite && !issuer ? new("issuer", legalUrl, DocumentExtraction.Digest(legal)) : null);
            Assert.Equal("transfer-pending", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
            var grant = ProfessionalPublication.Authorizations + (issuer ? ":0:" : ":1:");
            config[grant + "Id"] = source + ":" + key;
            config[grant + "Sha256"] = digest;
            config[grant + "Reference"] = "fixture-rights";
            config[grant + "MayPublish"] = "true";
            config[grant + "MayUpload"] = "true";
            config[grant + "Destination"] = luna.Destination;
            Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
        }
        if (verifiedSite)
            await Capture("issuer", legalUrl, legal, true, [request]);
        var legalTransfer = ProfessionalPublication.Authorizations + ":0:MayUpload";
        var profileTransfer = ProfessionalPublication.Authorizations + ":1:MayUpload";
        if (independentTransfers)
        {
            // Read the legal notice before the profile asks for its independent publisher review.
            await ResumeBatchesAsync(services, source, luna);
            Assert.Equal(2, reply.Calls);
            config[legalTransfer] = "false";
        }
        await Capture("article", url, text, false, verifiedSite ? [request, legalUrl] : []);
        if (independentTransfers)
        {
            Assert.Equal("evidence-pending", (await ResumeBatchesAsync(services, source, luna))?.Outcome);
            Assert.Equal(5, reply.Calls);
            Assert.False(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.professional_publication_receipt)"));
            Assert.Equal("affiliation-professionnelle", await db.QuerySingleAsync<string>("""
                SELECT (request_json::jsonb->>'input')::jsonb->'proposition'->>'nature'
                FROM knowledge.document_analysis_attempt WHERE contract_version = 'verified-decisions-v1'
                """));
            config[profileTransfer] = "false";
            config[legalTransfer] = "true";
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-admission' AND outcome = 'evidence-pending'
                """);
        }
        if (!verifiedSite)
        {
            Assert.Equal("BatchPending", await EnrichmentCatalog.Publication(publisher).Run(services, default));
            await BatchReplies.DrainAsync(dataSource, luna, ProfessionalPublication.BatchSource(config, source));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-admission' AND next_attempt_at IS NOT NULL
                """);
        }
        Assert.Equal("accepted", (await ResumeBatchesAsync(services, source, luna))?.Outcome);
        Assert.Equal(3 * answers.Count, reply.Calls);
        var message = await db.QuerySingleAsync<ObservationBatchAccepted>("""
            SELECT j.event_id AS "EventId",j.import_id AS "ImportId",j.source AS "Source",j.revision AS "Revision",
                   j.contract_version AS "ContractVersion"
            FROM events.event_journal j JOIN ingestion.professional_publication_receipt r ON r.batch_id = j.import_id
            JOIN knowledge.enrichment_request q ON q.admission_event_id = j.event_id AND q.input_revision = r.input_id
            WHERE j.source = @source AND (r.publisher_id IS NOT NULL) = @verifiedSite
            """, new { source, verifiedSite });
        var projection = new IdentityProjection(dataSource);
        await projection.ProjectAsync(message, default);
        await projection.ProjectAsync(message, default);
        Assert.Equal("directrice", await db.QuerySingleAsync<string>("""
            SELECT title FROM read_model.position WHERE source = @source AND effective_from IS NULL AND effective_to IS NULL
            """, new { source }));
        const string career = "SELECT count(*) FROM read_model.career_identity";
        Assert.Equal(2, await db.ExecuteScalarAsync<int>(career));
        Assert.Equal(request, await db.QuerySingleAsync<string>("SELECT DISTINCT request_key FROM knowledge.professional_publication_stock"));
        await store.WithdrawAsync(source, "document", verifiedSite ? legalUrl : url, default);
        await projection.RebuildAsync(source, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>(career));
        Assert.Equal(request, await db.QuerySingleAsync<string>(lead));
        Assert.Empty(await db.QueryAsync("SELECT * FROM knowledge.professional_publication_stock"));
        Assert.True(await db.QuerySingleAsync<bool>("SELECT same_episode FROM read_model.mandate_identity"));
    });

    internal static BatchReplies ConfirmedAffiliation(string text) =>
        new(JsonSerializer.Serialize(new RawFact("attribution", [new(1, text)])),
            JsonSerializer.Serialize(new NormalizedFact(1, "exercice", "affirme", "Alix Exemple", "directrice", "Société Exemple"), JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new DecisionReview("Alix Exemple", "confirmed", [new(1, text)], 1,
                Objet: "directrice", Portee: "Société Exemple", Prenom: "Alix", Nom: "Exemple"), JsonSerializerOptions.Web));

    // A provider completion permits another admission pass, without advancing an unrelated
    // scheduled retry or an edition that has deliberately been deferred by a test.
    internal static async Task<SnapshotResult?> ResumeBatchesAsync(IServiceProvider services, string source, LunaResponses luna)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        var configuration = services.GetRequiredService<IConfiguration>();
        var policy = ProfessionalPublication.BatchSource(configuration, source);
        await using var db = database.CreateConnection();
        var grants = configuration.GetSection(ProfessionalPublication.Authorizations).GetChildren().ToArray();
        SnapshotResult? accepted = null;
        for (var pass = 0; pass < 30; pass++)
        {
            var due = (await ProfessionalPublicationRepository.ResumeDueAsync(db, source, grants, default))
                .Select(work => work.Id).ToArray();
            var result = await ProfessionalPublication.ResumeAsync(services, source, default);
            if (result?.Outcome == "accepted")
                accepted = result;
            if (!await BatchReplies.DrainAsync(database, luna, policy))
                return accepted ?? result;
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-admission' AND input_revision = ANY(@due) AND next_attempt_at IS NOT NULL
                """, new { due });
        }
        throw new InvalidOperationException("Publication did not settle after 30 admission passes.");
    }

    [PostgreSqlFact]
    public Task InterruptedWindowIsRetriedBeforeTheAutomaticWindow() => WithDatabase(async (dataSource, db) =>
    {
        var config = new ConfigurationManager();
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton<IConfiguration>(config).AddSingleton(TimeProvider.System)
            .AddSingleton(new DocumentExtraction(dataSource, null)).BuildServiceProvider();
        const string source = FranceInvestStudiesConnector.Source;
        var first = new DateOnly(2025, 1, 1);
        var last = new DateOnly(2025, 1, 31);
        var incomplete = await ProfessionalPublicationWindows.ImportAsync(services, source, "2025-01-01..2025-01-31",
            (from, through, _) => Task.FromResult(false), default);
        Assert.Equal("partial", incomplete?.Outcome);
        var repeated = await ProfessionalPublicationWindows.ImportAsync(services, source, "auto", (from, through, _) =>
        {
            Assert.Equal((first, last), (from, through));
            return Task.FromResult(true);
        }, default);
        Assert.Equal("catalogue-collected", repeated?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("SELECT complete FROM ingestion.professional_publication_window"));
    });

    [PostgreSqlFact]
    public Task ScheduledPublicationAndSearchUseSharedWorkWithoutEligibleLead() => WithDatabase(async (dataSource, db) =>
    {
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton<IConfiguration>(new ConfigurationManager()).AddSingleton(TimeProvider.System)
            .AddSingleton(new DocumentExtraction(dataSource, null)).BuildServiceProvider();
        Assert.Equal("waiting", await EmployerAffiliationEnrichment.EnrichAsync(services, default));
        Assert.Equal("waiting", await GroupeSosAffiliationEnrichment.EnrichAsync(services, default));
        const string source = FranceInvestStudiesConnector.Source;
        var collection = await ProfessionalPublicationWindows.CollectAsync(services, source,
            (provider, selector, token) =>
            {
                Assert.Equal("auto", selector);
                return ProfessionalPublicationWindows.ImportAsync(provider, source, selector, (_, _, _) => Task.FromResult(true), token);
            }, DateTimeOffset.UtcNow, default);
        Assert.Equal("catalogue-collected", collection.Outcome);
        var archive = await ProfessionalPublicationWindows.CollectAsync(services, source,
            (provider, selector, token) =>
            {
                Assert.Equal("archive", selector);
                return ProfessionalPublicationWindows.ImportAsync(provider, source, selector,
                    (_, _, _) => throw new InvalidOperationException("Collecte d'archive sans demande"), token);
            }, DateTimeOffset.UtcNow, default);
        Assert.Equal("no-eligible-leads", archive.Outcome);
        Assert.Equal(TimeSpan.FromDays(1), archive.Delay);
    });

    [PostgreSqlFact]
    public Task RepeatedPartialWindowSplitsAndProviderCooldownIsShared() => WithDatabase(async (dataSource, db) =>
    {
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton<IConfiguration>(new ConfigurationManager()).AddSingleton(TimeProvider.System)
            .AddSingleton(new DocumentExtraction(dataSource, null)).BuildServiceProvider();
        const string source = GroupeSosNewsConnector.Source;
        const string selector = "2025-01-01..2025-01-31";
        for (var i = 0; i < 2; i++)
            Assert.Equal("partial", (await ProfessionalPublicationWindows.ImportAsync(services, source, selector,
                (_, _, _) => Task.FromResult(false), default))?.Outcome);
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.professional_publication_window WHERE NOT complete AND split_at IS NULL"));
        Assert.Equal("catalogue-collected", (await ProfessionalPublicationWindows.ImportAsync(services, source, "auto",
            (from, through, _) =>
            {
                Assert.Equal(new DateOnly(2025, 1, 17), from);
                Assert.Equal(new DateOnly(2025, 1, 31), through);
                return Task.FromResult(true);
            }, default))?.Outcome);
        var blockedUntil = DateTimeOffset.UtcNow.AddHours(1);
        Assert.Equal("rate-limited", (await ProfessionalPublicationWindows.ImportAsync(services, source, "archive",
            (_, _, _) => throw new PublicationRateLimitedException(blockedUntil), default))?.Outcome);
        Assert.Equal("rate-limited", (await ProfessionalPublicationWindows.ImportAsync(services, source, "auto",
            (_, _, _) => throw new InvalidOperationException("Collection pendant le délai fournisseur"), default))?.Outcome);
        Assert.True(await db.ExecuteScalarAsync<bool>("""
            SELECT blocked_until > statement_timestamp() + interval '30 minutes'
            FROM knowledge.enrichment_provider_cooldown WHERE provider = 'groupe-sos-news'
            """));
    });

    [PostgreSqlFact]
    public Task ReservedPublicationNeedsExactTransferAndWithdrawalAliases() => WithDatabase(async (dataSource, db) =>
    {
        const string source = FranceInvestStudiesConnector.Source;
        const string pdf = "https://www.franceinvest.eu/wp-content/uploads/2026/12/test.pdf";
        const string article = "https://www.franceinvest.eu/etude-test/";
        var digest = DocumentExtraction.Digest("pdf fictif");
        var destination = DocumentExtraction.Digest("Europe:fixture");
        const string externalId = "fixture:page:2";
        var config = new ConfigurationManager();
        config["Canonical:DocumentAnalysis:Region"] = "Europe";
        config["Canonical:DocumentAnalysis:ProjectId"] = "fixture";
        var grant = ProfessionalPublication.Authorizations + ":0:";
        config[grant + "Id"] = source + ":" + externalId;
        config[grant + "Sha256"] = DocumentExtraction.Digest("autre pdf");
        config[grant + "Reference"] = "fixture-rights";
        config[grant + "Destination"] = destination;
        config[grant + "MayPublish"] = "false";
        await using var services = new ServiceCollection().AddSingleton(dataSource)
            .AddSingleton<IConfiguration>(config).BuildServiceProvider();
        var document = new SourceDocument("fixture-edition", "France Invest", "Études", externalId,
            pdf + "#page=2", "Étude fictive", "2026-12-20T00:00:00Z", "2026-12-01", "test.pdf", "Droits réservés", digest);
        var piece = new ProfessionalPublication.Piece(document, ["Alix Exemple, directrice de Société Exemple."], ["Page PDF 2"], [pdf, article]);

        Assert.Equal("transfer-pending", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.document WHERE analysis_input IS NOT NULL"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        config[grant + "Sha256"] = digest;
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
        Assert.Equal("captured", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.enrichment_request WHERE kind='document-admission'"));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
        await new SnapshotStore(dataSource).WithdrawAsync(source, "document", article, default);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.available_document_reading"));
        Assert.Equal("withdrawn", await ProfessionalPublication.CaptureAsync(services, source, piece, default));
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
    });
}
