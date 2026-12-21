using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class JorfStockTests
{
    private const string Filename = "Freemium_jorf_global_20261108-140000.tar.gz";
    private const string TextId = "JORFTEXT990000000001";
    private const string FirstArticle = "JORFARTI990000000002";
    private const string SecondArticle = "JORFARTI990000000003";

    [PostgreSqlFact]
    public Task LeStockCompletConserveLaSignatureOmiseJusquAuRetraitDeLArticle() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = JorfAttributions.Source;
            var projection = new IdentityProjection(dataSource);
            var first = await JorfRemovalManifestTests.ReadAttributions(JorfRemovalManifestTests.AttributionArchive());
            var witness = Assert.Single(first.AttributionProofs!);
            var accepted = await JorfAttributions.AcceptAsync(dataSource, first, default);
            Assert.Equal(("accepted", 1), (accepted.Outcome, accepted.Observations));
            Assert.Equal("unchanged", (await JorfAttributions.AcceptAsync(dataSource, first, default)).Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision), default);

            const string visible = """
                SELECT p.article_excerpt, p.signature_excerpt, p.citations->0->>'locator'
                FROM ingestion.holder_evidence p
                JOIN ingestion.public_observation o ON o.id = p.observation_id
                JOIN ingestion.batch b ON b.id = p.batch_id
                JOIN knowledge.published_revision pub
                  ON (pub.source, pub.scope, pub.revision) = (b.source, b.publication_scope, b.revision)
                WHERE pub.visible
                """;
            Assert.Equal((witness.ArticleExcerpt, witness.SignatureExcerpt, witness.SourceCitations.Single().Locator),
                await db.QuerySingleAsync<(string, string, string)>(visible));

            var next = await JorfRemovalManifestTests.ReadAttributions(
                JorfRemovalManifestTests.AttributionArchive(citationDirection: "cible"),
                "Freemium_jorf_global_20261211-114907.tar.gz");
            var empty = await JorfAttributions.AcceptAsync(dataSource, next, default);
            Assert.Equal(("accepted", 0), (empty.Outcome, empty.Observations));
            Assert.Equal(0, await db.QuerySingleAsync<int>("SELECT received FROM ingestion.batch WHERE id = @BatchId", new { empty.BatchId }));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(empty.BatchId!.Value, source, empty.Revision), default);
            Assert.Equal("superseded", (await JorfAttributions.AcceptAsync(dataSource, first, default)).Outcome);
            Assert.True(await projection.RebuildAsync(source, default));
            Assert.Single(await db.QueryAsync(visible));

            var corrected = await JorfRemovalManifestTests.ReadAttributions(
                JorfRemovalManifestTests.AttributionArchive(citedDate: "2026-12-07"),
                "Freemium_jorf_global_20261212-114907.tar.gz");
            var update = await JorfAttributions.AcceptAsync(dataSource, corrected, default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(update.BatchId!.Value, source, update.Revision), default);
            Assert.Equal("2026-12-07", await db.QuerySingleAsync<string>(
                "SELECT citations->0->>'signedAt' FROM ingestion.holder_evidence"));

            await new SnapshotStore(dataSource).WithdrawAsync(JorfConnector.Source, "document", witness.ArticleId, default);
            Assert.Empty(await db.QueryAsync(visible));
            Assert.True(await projection.RebuildAsync(source, default));
            Assert.Empty(await db.QueryAsync(visible));
        });

    [PostgreSqlFact]
    public Task LeStockPublieLesDecisionsEtLeRetraitCibleResisteAUneReconstruction() =>
        WithDatabase(async (dataSource, db) =>
        {
            var snapshot = Stock('a');
            var firstFact = snapshot.Acts[0].Facts[0];
            var secondFact = snapshot.Acts[0].Facts[1];
            var projection = new IdentityProjection(dataSource);
            var accepted = await JorfStock.AcceptAsync(dataSource, snapshot, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, "jorf", accepted.Revision), default);

            const string decisions = "SELECT external_id FROM read_model.jorf_decision ORDER BY article_id";
            Assert.Equal(new[] { "jorf:decision:" + firstFact.Id, "jorf:decision:" + secondFact.Id },
                await db.QueryAsync<string>(decisions));
            Assert.Equal(("jorf:person:" + firstFact.Id, TextId, "nomination", "2026-10-28", "2026-11-02", "2026-11-04"),
                await db.QuerySingleAsync<(string, string, string, string, string, string)>("""
                    SELECT subject.source_entity_id, text_id, decision_kind, signed_on::text, published_on::text, effective_on::text
                    FROM read_model.jorf_decision d JOIN knowledge.identity subject ON subject.id = d.subject_id
                    WHERE article_id = @FirstArticle
                    """, new { FirstArticle }));
            Assert.Equal((firstFact.ContextLocator, "TESX2600001D", firstFact.ExtractedRoleTitle),
                await db.QuerySingleAsync<(string?, string, string?)>("""
                    SELECT context_locator, nor, extracted_role_title
                    FROM read_model.jorf_decision WHERE article_id = @FirstArticle
                    """, new { FirstArticle }));
            Assert.Equal(("1990-01-01", "2026-11-08", Filename),
                await db.QuerySingleAsync<(string, string, string)>("""
                    SELECT coverage_start::text, coverage_end::text, filename FROM read_model.jorf_coverage
                    """));

            Assert.Equal("unchanged", (await JorfStock.AcceptAsync(dataSource, snapshot, default)).Outcome);
            Assert.Single(await db.QueryAsync<string>("SELECT source FROM events.event_journal WHERE source = 'jorf'"));
            Assert.Single(await db.QueryAsync<string>("SELECT filename FROM read_model.jorf_coverage"));

            var selection = (accepted.BatchId.Value, new[] { FirstArticle });
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                snapshot with { Document = snapshot.Document with { Url = "https://example.test/other" } }, default, selection));
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                snapshot, default, (Guid.NewGuid(), [FirstArticle])));
            var pick = await JorfStock.AcceptAsync(dataSource, snapshot, default, selection);
            Assert.Equal("accepted", pick.Outcome);
            Assert.Equal(pick.BatchId, (await JorfStock.AcceptAsync(dataSource, snapshot, default, selection)).BatchId);
            Assert.Contains($":articles:{accepted.BatchId:D}:", await db.QuerySingleAsync<string>("""
                SELECT d.version FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id WHERE b.id = @BatchId
                """, new { pick.BatchId }));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(pick.BatchId!.Value, "jorf", pick.Revision), default);
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", FirstArticle, default);
            Assert.Equal("withdrawn", (await JorfStock.AcceptAsync(dataSource, snapshot, default, selection)).Outcome);
            Assert.Equal("jorf:decision:" + secondFact.Id, await db.QuerySingleAsync<string>(decisions));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal("jorf:decision:" + secondFact.Id, await db.QuerySingleAsync<string>(decisions));
        });

    [Fact]
    public void LaDelegationConserveLesClesDeLaListeEtLesClausesCitees()
    {
        const string first = "Alix Signatairefictive";
        const string second = "Alex Casdémonstratif";
        const string grant = "Délégation est donnée aux personnes suivantes, à l’effet de signer les actes de gestion :";
        const string names = $"Mme {first}, directrice, et M. {second}, directeur adjoint.";
        const string limit = "Sont exclus les engagements de dépenses.";
        var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
        {
            Title = "Arrêté du 28 octobre 2026 portant délégation de signature",
            Path = "article.xml",
            Segments = [grant, names, limit]
        };
        var owners = new Dictionary<string, string>();
        JorfFact Read(string holder) => JorfConnector.ReviewedDecision(article, 1, holder, null, [0, 1], owners);
        var deputy = Read(second);
        var director = Read(first);
        Assert.NotEqual(director.Id, deputy.Id);
        Assert.Equal((grant, names, second), (deputy.ContextExcerpt, deputy.Excerpt, deputy.PersonName));
        owners["jorf:person:" + director.Id] = second;
        Assert.Equal(director.Id, Read(second).Id);
        Assert.NotEqual(director.Id, Read(first).Id);

        var limited = JorfConnector.ReviewedDecision(article, 1, first, null, [0, 1, 2], owners);
        Assert.Equal((grant + "\n" + limit, names), (limited.ContextExcerpt, limited.Excerpt));
        Assert.Contains("segment 3", limited.ContextLocator);
        // The reviewed decision cites the limit separately from the list of recipients.
        Assert.Equal([(1, 0)], JorfConnector.CollectiveEntries(article.Title, article.Segments));
        Assert.Equal([(1, 0)], JorfConnector.CollectiveEntries(article.Title, [grant, names, $"Mme {first}."]));
        Assert.Equal([(2, 1)], JorfConnector.CollectiveEntries(article.Title, [grant, "Autres actes :", names]));
    }

    [PostgreSqlFact]
    public Task LaDelegationConserveLesDeuxBeneficiairesEtLimiteUnRefusALaRubriqueVisee() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string first = "Alix Signatairefictive";
            const string second = "Alex Casdémonstratif";
            const string title = "Arrêté du 28 octobre 2026 portant délégation de signature";
            const string heading = "Les personnes ci-après peuvent signer les actes de gestion :";
            const string member = $"Mme {first}, directrice, chargée des recours des agents à qui la délégation est refusée.";
            const string deputy = $"M. {second}, nommé le 3 novembre 2026.";
            const string limit = "Sont exclus les contrats.";
            const string denied = "La signature des dépenses est refusée à la personne suivante :";
            const string personnel = "Peut aussi signer les décisions de personnel :";
            const string kind = "delegation_signature";
            var snapshot = Stock('a');
            var act = snapshot.Acts.Single();
            string[] lines = [heading, member, deputy, limit, denied, member, personnel, member];
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = lines
            };
            snapshot = snapshot with { Acts = [act with { Title = title, Facts = [act.Facts[0]], Readings = [article] }] };
            var raw = new RawFact("Signatures", lines.Select((line, i) => new RawCitation(i + 2, line)).ToArray());
            var proposals = new[] { first, second, "directrice" }.Select(name => JsonSerializer.Serialize(
                new NormalizedFact(1, kind, "affirme", name, Date: new("3 novembre 2026", "2026-11-03")), JsonSerializerOptions.Web));
            using var transport = ReadingReplies(JsonSerializer.Serialize(raw), string.Join('\n', proposals), input =>
            {
                Assert.Equal([title, .. lines], input.GetProperty("passages").Deserialize<string[]>()!);
                var question = input.GetProperty("proposition");
                Assert.Equal(3, question.EnumerateObject().Count());
                Assert.Equal(kind, question.GetProperty("nature").GetString());
                var name = question.GetProperty("titulaire").GetString()!;
                var passage = question.GetProperty("passage").GetInt32();
                return passage switch
                {
                    7 => new(name, "contradicted", [new(6, denied), new(7, member)], 7, Negation: "est refusée"),
                    9 => new(name, "confirmed", [new(2, heading), new(8, personnel), new(9, member)],
                        9, Objet: "signer les décisions de personnel"),
                    _ => new(name, "confirmed", [new(2, heading), new(passage, lines[passage - 2]), new(5, limit)],
                        passage, Objet: "signer les actes de gestion", Exceptions: [limit])
                };
            });
            using var http = new HttpClient(transport);
            using var catalogue = new StockCatalogue();
            var (service, config, luna) = AuthorizedStock(dataSource, catalogue, http, snapshot.Document.Sha256);
            var projection = new IdentityProjection(dataSource);
            var result = await ReadWithBatchAsync(dataSource, service, config, luna, snapshot);
            Assert.Equal(6, transport.Calls);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision), default);
            const string decisions = """
                SELECT subject_name, context_excerpt, excerpt, effective_on::text FROM read_model.jorf_decision
                WHERE decision_kind = 'delegation_signature' ORDER BY subject_name, locator
                """;
            var context = heading + "\n" + limit;
            Assert.Equal([(second, context, deputy, (string?)null), (first, context, member, null),
                (first, heading + "\n" + personnel, member, null)],
                await db.QueryAsync<(string, string, string, string?)>(decisions));

            config["Canonical:DocumentAnalysis:Region"] = config["Canonical:DocumentAnalysis:ProjectId"] = null;
            Assert.Equal("unchanged", (await service.ImportSnapshotAsync(snapshot, default)).Outcome);
            Assert.Equal(6, transport.Calls);
            await AcceptAndProjectAsync(dataSource, projection, Daily('b', 9) with { ReplacedArticles = [article] });
            Assert.Equal(3, (await db.QueryAsync<string>(decisions)).Count());
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_binding b SET withdrawn_at = statement_timestamp()
                FROM knowledge.document_analysis_attempt a WHERE b.attempt_id = a.id AND a.contract_version = 'verified-decisions-v1'
                  AND a.anchored_facts -> 0 ->> 'titulaire' = @first AND a.anchored_facts -> 0 ->> 'passage' = '3'
                """, new { first }));
            Assert.Equal([second, first], await db.QueryAsync<string>(decisions));

            var amended = article with { Segments = [heading, member, deputy, "Sont exclus les permis.", denied, member] };
            await AcceptAndProjectAsync(dataSource, projection, Daily('c', 10) with { ReplacedArticles = [amended] });
            Assert.Empty(await db.QueryAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task LaDelegationHistoriqueDisparaitQuandLaListeNeComprendPlusLeTitulaire() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Alix Signatairefictive";
            const string title = "Arrêté du 28 octobre 2026 portant délégation de signature";
            const string heading = "Délégation est donnée aux personnes suivantes, à l’effet de signer les actes de gestion :";
            const string member = $"Mme {holder}, directrice.";
            const string correction = "La liste des délégataires prend fin ici. La personne mentionnée au paragraphe suivant ne reçoit pas cette délégation.";
            var stock = Stock('a');
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = [heading, member]
            };
            var witness = JorfConnector.ReviewedDecision(article with { ArticleId = FirstArticle, Path = "first.xml" },
                1, holder, null, [0, 1], new Dictionary<string, string>());
            stock = stock with { Acts = [stock.Acts.Single() with { Title = title, Facts = [witness], Readings = [article] }] };
            var raw = new RawFact("Signature", [new(2, heading), new(3, member)]);
            var normalized = new NormalizedFact(1, "delegation_signature", "affirme", holder);
            using var transport = ReadingReplies(JsonSerializer.Serialize(raw),
                JsonSerializer.Serialize(normalized, JsonSerializerOptions.Web), _ => new(holder, "confirmed", [new(2, heading), new(3, member)],
                    3, Objet: "signer les actes de gestion"));
            using var http = new HttpClient(transport);
            using var catalogue = new StockCatalogue();
            var (service, config, luna) = AuthorizedStock(dataSource, catalogue, http, stock.Document.Sha256);
            var projection = new IdentityProjection(dataSource);
            await AcceptAndProjectAsync(dataSource, projection, stock);
            var imported = await ReadWithBatchAsync(dataSource, service, config, luna, stock);
            Assert.Equal("accepted", imported.Outcome);

            // Before migration 498, published readings carried only their analysis binding.
            var documentId = await db.QuerySingleAsync<long>("""
                UPDATE ingestion.nominal_decision_observation n SET review_binding_id = NULL
                FROM knowledge.document_analysis_binding b
                WHERE n.batch_id = @BatchId AND n.article_id = @SecondArticle AND n.review_binding_id IS NOT NULL
                  AND b.binding_id = n.analysis_binding_id AND starts_with(b.request_key, 'reading:')
                RETURNING b.input_document_id
                """, new { imported.BatchId, SecondArticle });
            await projection.ProjectAsync(ObservationBatchAccepted.Create(imported.BatchId!.Value, "jorf", imported.Revision), default);

            Task<IEnumerable<string>> Support() => db.QueryAsync<string>("""
                SELECT article_id FROM read_model.jorf_decision WHERE decision_kind = 'delegation_signature'
                    AND subject_name = @holder AND excerpt = @member AND context_excerpt = @heading ORDER BY article_id
                """, new { holder, member, heading });
            Assert.Equal([FirstArticle, SecondArticle], await Support());
            config["Canonical:DocumentAnalysis:Region"] = config["Canonical:DocumentAnalysis:ProjectId"] = null;
            await AcceptAndProjectAsync(dataSource, projection, Daily('b', 9) with { ReplacedArticles = [article] });
            Assert.Equal([FirstArticle, SecondArticle], await Support());
            var extended = article with { Segments = [heading, "1° M. Alex Autrefictif, adjoint ;", member] };
            await AcceptAndProjectAsync(dataSource, projection, Daily('d', 10) with { ReplacedArticles = [extended] });
            Assert.Equal([FirstArticle, SecondArticle], await Support());

            var amended = article with { Segments = [heading, correction, member] };
            await AcceptAndProjectAsync(dataSource, projection, Daily('c', 11) with { ReplacedArticles = [amended] });
            Assert.Equal(FirstArticle, Assert.Single(await Support()));
            Assert.Equal("unchanged", (await service.ImportSnapshotAsync(stock, default)).Outcome);
            Assert.Equal(FirstArticle, Assert.Single(await Support()));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(FirstArticle, Assert.Single(await Support()));
            Assert.Equal((title, heading, member), await db.QuerySingleAsync<(string, string, string)>("""
                SELECT d.title, d.analysis_input->'Passages'->>1, d.analysis_input->'Passages'->>2
                FROM ingestion.document d JOIN ingestion.available_document_reading available USING (id)
                WHERE d.id = @documentId
                """, new { documentId }));
            Assert.Equal(3, transport.Calls);
        });

    [PostgreSqlFact]
    public Task LaDelegationRetireeParUneLectureCibleeResteRetireeSansNouvelleRevision() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Alix Signatairefictive";
            const string clause = $"Délégation est donnée à Mme {holder}, à l'effet de signer les actes de gestion.";
            const string denial = "Cette délégation est retirée.";
            const string title = "Arrêté du 28 octobre 2026 portant délégation de signature";
            var stock = Stock('a');
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = [clause, denial]
            };
            var native = JorfConnector.ReviewedDecision(article, 0, holder, null, [0], new Dictionary<string, string>());
            var act = stock.Acts.Single() with { Title = title, Facts = [native], Readings = [article] };
            stock = stock with { Acts = [act] };
            var projection = new IdentityProjection(dataSource);
            var baseline = await JorfStock.AcceptAsync(dataSource, stock, default);
            var batch = baseline.BatchId!.Value;
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, "jorf", baseline.Revision), default);
            const string count = "SELECT count(*) FROM read_model.jorf_decision";
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(count));

            using var transport = ReadingReplies(
                JsonSerializer.Serialize(new RawFact("Signature", [new(2, clause), new(3, denial)])),
                JsonSerializer.Serialize(new NormalizedFact(1, native.Kind, "affirme", holder), JsonSerializerOptions.Web),
                _ => new(holder, "contradicted", [new(2, clause), new(3, denial)], 2, Negation: denial));
            using var http = new HttpClient(transport);
            using var catalogue = new StockCatalogue();
            var (service, config, luna) = AuthorizedStock(dataSource, catalogue, http, stock.Document.Sha256);
            var selected = await ReadWithBatchAsync(dataSource, service, config, luna, stock, (batch, [SecondArticle]));
            Assert.Equal(batch, selected.BatchId);
            Assert.Equal(3, transport.Calls);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(count));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(count));

            JorfSnapshot Late(char hash, int day) => Stock(hash, day) with
            {
                Acts = [act],
                Stock = new("stock:2026", new DateOnly(2026, 1, 1), new DateOnly(2026, 11, day))
            };
            await AcceptAndProjectAsync(dataSource, projection, Late('b', 6));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(count));
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_binding b SET withdrawn_at = statement_timestamp()
                FROM knowledge.document_analysis_attempt a WHERE b.attempt_id = a.id
                  AND a.anchored_facts -> 0 ->> 'verdict' = 'contradicted'
                """));
            await AcceptAndProjectAsync(dataSource, projection, Late('c', 7));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(count));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(count));
        });

    [Fact]
    public void LeMaintienSansFonctionNeReprendQueLaDateDEffetAttestee()
    {
        const string holder = "Iris Nomimaginaire";
        const string measure = $"Mme {holder} et Mme Aude Fictivedeux sont maintenues en détachement, à compter du 3 novembre 2026.";
        var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
        {
            Title = "Arrêté du 28 octobre 2026 portant maintien en détachement",
            Path = "article.xml",
            Segments = [measure]
        };

        JorfFact? Read(string day, string line = measure) => JorfConnector.CitedSecondment(
            article with { Segments = [line] }, 0, holder, "maintien_detachement", day, [(0, line)]);
        var fact = Assert.IsType<JorfFact>(Read("2026-11-03"));
        Assert.Equal("2026-11-03", fact.EffectiveAt);
        Assert.Null(fact.ExtractedRoleTitle);
        Assert.Null(Assert.IsType<JorfFact>(Read("2026-11-02")).EffectiveAt);

        const string other = $"Mme {holder} est maintenue dans ses fonctions après son retour de détachement.";
        Assert.Null(Read("2026-11-03", other));
        const string prior = $"Mme {holder}, affectée au service à compter du 3 novembre 2026, est maintenue en détachement.";
        const string after = $"Mme {holder} et Mme Aude Fictivedeux sont maintenues en détachement auprès du service où elles avaient été affectées à compter du 3 novembre 2026.";
        Assert.Null(Assert.IsType<JorfFact>(Read("2026-11-03", prior)).EffectiveAt);
        Assert.Null(Assert.IsType<JorfFact>(Read("2026-11-03", after)).EffectiveAt);
    }

    private static (JorfStock, IConfiguration, LunaResponses) AuthorizedStock(NpgsqlDataSource dataSource, StockCatalogue catalogue,
        HttpClient http, string digest)
    {
        var luna = new LunaResponses(http, "test", "qualification", europe: false);
        var config = Grant(luna, digest);
        config["Canonical:DocumentAnalysis:Region"] = "Global";
        config["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
        return (new JorfStock(dataSource, new JorfConnector(catalogue, TimeProvider.System),
            new JorfCatalogueReader(catalogue), config, new DocumentExtraction(dataSource, luna)), config, luna);
    }

    private static IConfiguration Grant(LunaResponses luna, string digest)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        const string grant = JorfStock.Authorizations + ":0:";
        config[grant + "Id"] = SecondArticle;
        config[grant + "Sha256"] = digest;
        config[grant + "Destination"] = luna.Destination;
        config[grant + "Reference"] = "qualification-jorf";
        config[grant + "MayPublish"] = "true";
        config[grant + "MayUpload"] = "true";
        return config;
    }

    private static async Task<SnapshotResult> ReadWithBatchAsync(NpgsqlDataSource dataSource, JorfStock stock,
        IConfiguration configuration, LunaResponses luna, JorfSnapshot snapshot, (Guid BaseId, string[] Articles)? selection = null)
    {
        Guid? projected = null;
        async Task ProjectIntermediateAsync(SnapshotResult accepted)
        {
            if (accepted.Outcome == "accepted" && accepted.BatchId != projected)
            {
                await new IdentityProjection(dataSource).ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, "jorf", accepted.Revision), default);
                projected = accepted.BatchId;
            }
        }
        var result = await stock.ImportSnapshotAsync(snapshot, default, selection);
        if (selection is null && result.Outcome == "accepted")
        {
            // The archive must be available before a file can be sent.
            await ProjectIntermediateAsync(result);
            var replay = await stock.ImportSnapshotAsync(snapshot, default);
            if (replay.Outcome != "unchanged")
                result = replay;
        }

        var source = JorfReading.BatchSource(dataSource, configuration);
        while (await BatchReplies.DrainAsync(dataSource, luna, source))
        {
            // Independent facts can already have an accepted receipt while a review is pending.
            await ProjectIntermediateAsync(result);
            var replay = await stock.ImportSnapshotAsync(snapshot, default, selection);
            if (replay.Outcome != "unchanged" || result.Outcome != "accepted")
                result = replay;
        }
        return result;
    }

    [Fact]
    public void LaDateDansUnAutreAlineaCompleteLaMemeNomination()
    {
        const string holder = "Lison Nomfictive";
        const string role = "ministre des plans";
        const string date = "La nomination prend effet le 6 novembre 2026.";
        var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
        {
            Path = "article.xml",
            Segments = [$"Mme {holder} est nommée {role}.", date]
        };
        var owners = new Dictionary<string, string>();
        var initial = JorfConnector.ReviewedDecision(article, 0, holder, null, [0], owners, role);
        var dated = JorfConnector.ReviewedDecision(article, 0, holder, "2026-11-06", [0, 1], owners, role);
        Assert.Equal((initial.Id, date, "2026-11-06"), (dated.Id, dated.ContextExcerpt, dated.EffectiveAt));
    }

    [Fact]
    public void LaDateContesteeResteInconnueSansPerdreLaFonctionCorroboree()
    {
        const string holder = "Lison Nomfictive";
        const string role = "ministre des plans";
        RawCitation[] proof = [new(2, $"Mme {holder} est nommée {role}."),
            new(3, "Effet le 5 novembre 2026 sauf pour le premier alinéa, le 6 novembre 2026.")];
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, role,
            Date: new("6 novembre 2026", "2026-11-06"));
        var review = new DecisionReview(holder, "confirmed", proof, 2, Objet: role, Fonction: role,
            Date: new("5 novembre 2026", "2026-11-05"));
        RawFact[] raw = [new("Nomination", proof)];

        var appointment = Assert.IsType<DecisionReview>(CitedAppointment.Confirm(review, [proposal], raw));
        Assert.Equal(role, appointment.Fonction);
        Assert.Null(appointment.Date);
        var other = review with { Preuves = [proof[0], new(4, "Mme Iris Solfictive prend ses fonctions le 5 novembre 2026.")] };
        Assert.Equal([proof[0]], CitedAppointment.Confirm(other, [proposal], raw)!.Preuves);
        var agreed = review with { Date = proposal.Date };
        Assert.Equal(proposal.Date, CitedAppointment.Confirm(agreed, [proposal], raw)!.Date);

        var confirming = proposal with { Date = review.Date };
        var undated = proposal with { Date = null };
        NormalizedFact[] competing = [confirming, proposal];
        Assert.Equal(competing, DocumentNormalization.Check(competing, raw).ToArray());
        Assert.True(review.Anchored(["Composition", proof[0].Quote, proof[1].Quote], holder, 2, appointment: true));

        AssertCorroborated([confirming, proposal], null);
        AssertCorroborated([proposal, confirming], null);
        AssertCorroborated([confirming, confirming], review.Date);
        AssertCorroborated([confirming, undated], review.Date);
        AssertCorroborated([undated, confirming], review.Date);

        RawCitation sibling = new(2, "Mme Iris Solfictive prend ses fonctions le 6 novembre 2026.");
        RawCitation clause = new(3, proof[0].Quote + " Effet le 5 novembre 2026.");
        RawFact[] neighbours = [new("Nomination", [clause]), new("Autre nomination", [sibling])];
        var contrasted = review with { Passage = 3, Preuves = [sibling, clause] };
        var duplicate = undated with { Appuis = [2] };
        Assert.Equal([clause], CitedAppointment.Confirm(contrasted, [confirming, duplicate], neighbours)!.Preuves);
        Assert.Equal([clause], CitedAppointment.Confirm(contrasted, [duplicate, confirming], neighbours)!.Preuves);

        void AssertCorroborated(NormalizedFact[] proposals, CitedDate? expectedDate)
        {
            var supported = Assert.IsType<DecisionReview>(CitedAppointment.Confirm(review, proposals, raw));
            Assert.Equal(role, supported.Fonction);
            Assert.Equal(proof, supported.Preuves);
            Assert.Equal(expectedDate, supported.Date);
        }
    }

    [Fact]
    public void LaTutelleExtraiteSeparementDoitCorrespondreALaMemeNomination()
    {
        const string holder = "Lison Nomfictive";
        const string office = "Auprès de la ministre des cartes";
        const string remit = "chargée des plans";
        const string role = "ministre déléguée auprès de la ministre des cartes, " + remit;
        RawCitation[] proof = [new(2, "Sont nommés ministres délégués :"), new(3, office + " :"),
            new(4, $"Mme {holder}, {remit}.")];
        RawFact[] raw = [new("Nomination", proof)];
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, "ministre déléguée " + remit, office,
            Qualite: "ministres délégués", Portee: office, Objet: remit);
        var review = new DecisionReview(holder, "confirmed", proof, 4, Objet: remit, Portee: office,
            Fonction: role, Qualite: "ministres délégués", Accord: "ministre déléguée");

        Assert.Equal(role, CitedAppointment.Confirm(review, [proposal], raw)!.Fonction);
        Assert.Null(CitedAppointment.Confirm(review, [proposal with { Portee = "Auprès du ministre des ateliers" }], raw));
        Assert.Null(CitedAppointment.Confirm(review, [proposal with { Qualite = "secrétaires d’État" }], raw));
        Assert.Null(CitedAppointment.Confirm(review, [proposal with { Objet = "chargée des cartes" }], raw));
        Assert.Null(CitedAppointment.Confirm(review, [proposal with { Organisme = "Auprès du ministre des ateliers" }], raw));
        const string invented = "secrétaire d’État auprès de la ministre des cartes, " + remit;
        var mismatch = review with { Fonction = invented };
        Assert.Null(CitedAppointment.Confirm(mismatch, [proposal with { Fonction = invented }], raw));
        const string unsupported = "ministre diplomatique auprès de la ministre des cartes, " + remit;
        Assert.Null(CitedAppointment.Confirm(review with { Fonction = unsupported }, [proposal with { Fonction = unsupported }], raw));
        Assert.Null(CitedAppointment.Confirm(review with { Fonction = unsupported }, [proposal with { Fonction = unsupported }],
            [new($"{holder} est nommée {unsupported}.", proof)]));

        const string alternate = "ministre déléguée, " + remit + ", auprès de la ministre des cartes";
        var reversed = review with { Fonction = alternate };
        var first = proposal with { Fonction = role, Organisme = null };
        var last = first with { Fonction = alternate };
        var shorter = review with { Objet = "des plans" };
        var supportedAssignment = CitedAppointment.Confirm(shorter, [first], raw);
        Assert.Equal(role, supportedAssignment?.Fonction);
        Assert.Equal(remit, supportedAssignment?.Objet);
        Assert.Null(CitedAppointment.Confirm(shorter, [first], raw, proof[2].Quote + " Responsable des plans."));
        Assert.Equal(remit, CitedAppointment.Confirm(shorter, [first], raw,
            proof[2].Quote + " Responsable des plans-cadres.")?.Objet);
        var clipped = proof[..2].Append(new RawCitation(4, $"Mme {holder}, des plans.")).ToArray();
        Assert.Null(CitedAppointment.Confirm(shorter with { Preuves = clipped }, [first], raw));
        Assert.Null(CitedAppointment.Confirm(shorter, [first], [new(raw[0].Statement, clipped)]));
        Assert.True(reversed.Anchored(["Composition", proof[0].Quote, proof[1].Quote, proof[2].Quote],
            holder, 4, appointment: true));
        Assert.Equal(alternate, CitedAppointment.Confirm(reversed, [last], raw)?.Fonction);
        Assert.Equal(alternate, CitedAppointment.Confirm(reversed, [first], raw)?.Fonction);
        Assert.Equal(role, CitedAppointment.Confirm(review, [last], raw)?.Fonction);
        Assert.Null(CitedAppointment.Confirm(review, [last with
        {
            Fonction = "ministre déléguée, " + remit + ", auprès du ministre des ateliers"
        }], raw));

        RawCitation[] repeated = [proof[0], proof[1], proof[0] with { Passage = 4 },
            proof[1] with { Passage = 5 }, proof[2] with { Passage = 6 }];
        RawFact[] readings = [new("Premier appui", [repeated[0], repeated[1], repeated[4]]),
            new("Second appui", repeated[2..])];
        var supported = review with { Passage = 6, Preuves = repeated };
        var duplicate = proposal with { N = 2 };
        Assert.Equal(repeated, CitedAppointment.Confirm(supported, [proposal, duplicate], readings)?.Preuves);
        Assert.Equal(repeated, CitedAppointment.Confirm(supported, [duplicate, proposal], readings)?.Preuves);
    }

    [Fact]
    public void LaTutelleDUnTitrePersonnelPeutEtreNormaliseeSeparement()
    {
        const string holder = "Lison Nomfictive";
        const string role = "ministre auprès du ministre des cartes";
        RawCitation[] proof = [new(2, $"Mme {holder} est nommée {role}.")];
        RawFact[] raw = [new("Nomination", proof)];
        var review = new DecisionReview(holder, "confirmed", proof, 2, Objet: role,
            Portee: "auprès du ministre des cartes", Fonction: role);
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, "ministre", "ministre des cartes");

        Assert.Equal(role, CitedAppointment.Confirm(review, [proposal], raw)?.Fonction);
        Assert.Null(CitedAppointment.Confirm(review, [proposal with { Organisme = "ministre des ateliers" }], raw));
        Assert.Null(CitedAppointment.Confirm(review, [proposal with { Organisme = null }], raw));
    }

    [Theory]
    [InlineData("chargée des plans", "ministre chargée des plans de la culture", null, false)]
    [InlineData("chargée des plans auprès du conseil", "ministre de la culture, chargée des plans auprès du conseil", "auprès du conseil", true)]
    public void LaQualiteEtLAttributionCiteesRestentEntieres(string remit, string title, string? scope, bool expected)
    {
        const string holder = "Lison Nomfictive";
        const string quality = "ministre de la culture";
        RawCitation[] proof = [new(2, "Est nommée " + quality + " :"), new(3, $"Mme {holder}, {remit}.")];
        var review = new DecisionReview(holder, "confirmed", proof, 3, Objet: remit,
            Portee: scope,
            Fonction: title, Qualite: quality);
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, quality + ", " + remit);

        Assert.Equal(expected, CitedAppointment.Confirm(review, [proposal], [new("Nomination", proof)]) is not null);
    }

    [Fact]
    public void LesAttributionsDeDeuxPersonnesSurLaMemeLigneRestentDistinctes()
    {
        const string first = "Lison Nomfictive";
        const string second = "Iris Solfictive";
        const string remit = "chargée des plans";
        const string other = "chargée des archives";
        const string line = $"Sont nommées Mme {first}, {remit}, et Mme {second}, {other}.";

        Assert.True(JorfConnector.OwnAppointment(line, first, remit));
        Assert.True(JorfConnector.OwnAppointment(line, second, other));
        Assert.False(JorfConnector.OwnAppointment(line, first, other));
        Assert.False(JorfConnector.OwnAppointment(line, second, null));
        Assert.False(JorfConnector.OwnAppointment(line.Replace(second, first), first, remit));

        const string withdrawal = "La nomination au titre des plans est annulée.";
        const string otherDenial = "La seconde nomination est annulée.";
        const string shared = line + " " + otherDenial;
        RawCitation[] proof = [new(2, shared), new(3, withdrawal)];
        var correction = new DecisionReview(first, "contradicted", proof, 2, Objet: remit, Negation: withdrawal);
        bool Denied(DecisionReview review) => JorfReading.DeniesAppointment(review, ["Composition", shared, withdrawal],
            [new(1, "nomination", "nie", first)], [new("Retrait", proof)]);
        Assert.True(Denied(correction));
        Assert.False(Denied(correction with { Objet = other }));
        Assert.False(Denied(correction with { Objet = null }));
        Assert.False(Denied(correction with { Negation = otherDenial }));
    }

    [Fact]
    public void LeMotDeLaMissionNeVautPasAccordDeLaQualite()
    {
        const string holder = "Alix Exemple";
        const string mission = "auprès du conseiller juridique";
        const string title = "conseiller " + mission;
        RawCitation[] proof = [new(2, "Sont nommés conseillers :"), new(3, $"M. {holder}, {mission}.")];
        RawFact[] raw = [new("Nomination", proof)];
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, title, Qualite: "conseillers", Objet: mission);
        var review = new DecisionReview(holder, "confirmed", proof, 3, Objet: mission, Fonction: title, Qualite: "conseillers");

        Assert.True(CitedAppointment.NeedsForm([proposal], raw, holder, 3));
        Assert.Null(CitedAppointment.Confirm(review, [proposal], raw));
        Assert.NotNull(CitedAppointment.Confirm(review with { Accord = "conseiller" }, [proposal], raw));
    }

    [Fact]
    public void LaVirguleNePermetPasDeDeplacerUnePartieDeLaQualite()
    {
        const string holder = "Alix Exemple";
        const string mission = "de la recherche";
        const string title = "directeur de la recherche, adjoint";
        const string quality = "directeur, adjoint";
        RawCitation[] proof = [new(2, $"Est nommé {quality} :"), new(3, $"M. {holder}, {mission}.")];
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, title, Qualite: quality, Objet: mission);
        var review = new DecisionReview(holder, "confirmed", proof, 3, Objet: mission, Fonction: title, Qualite: quality);

        Assert.Null(CitedAppointment.Confirm(review, [proposal], [new("Nomination", proof)]));
    }

    [Fact]
    public void LaMissionDuVoisinNeCompletePasUnObjetPlusCourt()
    {
        const string holder = "Alix Exemple";
        const string shortForm = "chargée des plans";
        const string full = shortForm + " et des cartes";
        const string line = $"Mme {holder}, {shortForm}, et Mme Charlie Fictive, {full}.";
        RawCitation[] proof = [new(2, line)];
        var review = new DecisionReview(holder, "confirmed", proof, 2, Objet: shortForm, Fonction: full);
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, full, Objet: full);

        Assert.Null(CitedAppointment.Confirm(review, [proposal], [new(full, proof)]));
    }

    [Fact]
    public void LeRefusDirectNeChangePasDeMissionEntreLesLectures()
    {
        const string holder = "Alix Exemple";
        const string line = $"Mme {holder}, chargée des plans et des archives, nomination annulée.";
        RawCitation[] proof = [new(2, line)];
        var refusal = new DecisionReview(holder, "contradicted", proof, 2, Objet: "chargée des plans", Negation: "nomination annulée");
        bool Denied(string? assignment) => JorfReading.DeniesAppointment(refusal, ["Composition", line],
            [new(1, "nomination", "nie", holder, Objet: assignment)], [new(line, proof)]);

        Assert.True(Denied(null));
        Assert.True(Denied(refusal.Objet));
        Assert.False(Denied("des archives"));
    }

    [Fact]
    public void LeRetraitDeLaNominationDUnTiersNeRevoquePasLaPremiere()
    {
        const string holder = "Lison Nomfictive";
        bool Denied(string withdrawal)
        {
            string[] passages = ["Composition", $"Mme {holder} est nommée ministre des plans.", withdrawal];
            RawCitation[] proof = [new(2, passages[1]), new(3, withdrawal)];
            var review = new DecisionReview(holder, "contradicted", proof, 2, Negation: withdrawal);
            return JorfReading.DeniesAppointment(review, passages, [new(1, "nomination", "nie", holder)],
                [new("Retrait", proof)]);
        }

        Assert.False(Denied("La nomination de Mme Iris Solfictive est annulée."));
        Assert.True(Denied("La première nomination de cet article est retirée."));
    }

    [Fact]
    public void LeRefusNeChangePasDeTutelleEntreLesLectures()
    {
        const string holder = "Lison Nomfictive";
        const string office = "Auprès de la ministre des cartes";
        const string other = office + " et des ateliers";
        string[] lines = ["Composition", office, other, $"Mme {holder}, chargée des plans.", "La dernière nomination est annulée."];
        RawCitation[] proof = [new(2, office), new(3, other), new(4, lines[3]), new(5, lines[4])];
        var refusal = new DecisionReview(holder, "contradicted", proof, 4, Portee: other, Negation: lines[4]);
        bool Denied(string authority) => JorfReading.DeniesAppointment(refusal, lines,
            [new(1, "nomination", "nie", holder, Organisme: authority)], [new(lines[4], proof)]);

        Assert.False(Denied(office));
        Assert.True(Denied("ministre des cartes et des ateliers"));
        Assert.True(Denied(other));
    }

    [Fact]
    public void LeRefusPeutViserUneTutelleDansLaLignePersonnelle()
    {
        const string holder = "Lison Nomfictive";
        const string office = "ministre des cartes";
        const string title = "ministre auprès du " + office + ", chargée des plans";
        string[] lines = ["Composition", $"Mme {holder} est nommée {title}.", "Cette nomination est annulée."];
        RawCitation[] proof = [new(2, lines[1]), new(3, lines[2])];
        var refusal = new DecisionReview(holder, "contradicted", proof, 2, Objet: title, Negation: lines[2]);
        bool Denied(string authority) => JorfReading.DeniesAppointment(refusal, lines,
            [new(1, "nomination", "nie", holder, Organisme: authority)], [new(lines[2], proof)]);

        Assert.True(Denied(office));
        Assert.False(Denied("ministre des ateliers"));
    }

    [Fact]
    public void LeChapeauCollectifPeutPorterLaFonctionEntiere()
    {
        const string holder = "Lison Nomfictive";
        const string role = "ministre déléguée";
        RawCitation[] proof = [new(2, "Sont nommés ministres délégués :"), new(3, $"Mme {holder}.")];
        var proposal = new NormalizedFact(1, "nomination", "affirme", holder, role, Qualite: "ministres délégués");
        var review = new DecisionReview(holder, "confirmed", proof, 3, Fonction: role, Qualite: "ministres délégués", Accord: role);

        Assert.Equal(role, CitedAppointment.Confirm(review, [proposal], [new("Nomination", proof)])?.Fonction);

        const string firstTitle = "ministre des sports";
        const string adjacentTitle = "ministre des ports";
        RawCitation[] other = [new(2, "Est nommée " + firstTitle + " :"), proof[1]];
        Assert.Null(CitedAppointment.Confirm(review with { Preuves = other, Qualite = firstTitle, Fonction = adjacentTitle, Accord = null },
            [proposal with { Qualite = firstTitle, Fonction = adjacentTitle }], [new(adjacentTitle, other)]));
    }

    [PostgreSqlFact]
    public Task LaNominationGouvernementalePublieSeulementLaFonctionCorroboreeSousSaTutelle() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Lison Nomfictive";
            const string title = "Décret du 28 octobre 2026 relatif à la composition du Gouvernement";
            const string quality = "ministres délégués";
            const string heading = $"Sont nommés {quality} :";
            const string firstOffice = "Auprès de la ministre des cartes fictives";
            const string secondOffice = "Auprès du ministre des ateliers imaginaires";
            const string firstRemit = "chargée des indices imaginaires";
            const string secondRemit = "chargée des plans factices";
            const string firstRole = "ministre déléguée auprès de la ministre des cartes fictives, " + firstRemit;
            const string secondRole = "ministre déléguée auprès du ministre des ateliers imaginaires, " + secondRemit;
            const string firstLine = $"Mme {holder}, {firstRemit} ;";
            const string secondLine = $"Mme {holder}, {secondRemit}.";
            const string endRole = "ministre des archives";
            const string ending = $"Il est mis fin aux fonctions de Mme {holder}, {endRole}.";
            string[] lines = [heading, firstOffice + " :", firstLine, secondOffice + " :", secondLine, ending];
            var snapshot = Stock('a');
            var act = snapshot.Acts.Single();
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = lines
            };
            snapshot = snapshot with { Acts = [act with { Title = title, Facts = [act.Facts[0]], Readings = [article] }] };

            RawCitation[] firstContext = [new(2, heading), new(3, lines[1])];
            RawCitation firstMention = new(4, firstLine);
            RawCitation[] firstEvidence = [new(1, title), .. firstContext, firstMention];
            RawCitation[] secondEvidence = [new(1, title), new(2, heading), new(5, lines[3]), new(6, secondLine)];
            var raw = string.Join('\n', JsonSerializer.Serialize(new RawFact(heading, firstContext)),
                JsonSerializer.Serialize(new RawFact(firstLine, [firstMention])),
                JsonSerializer.Serialize(new RawFact(secondLine, secondEvidence)),
                JsonSerializer.Serialize(new RawFact(ending, [new(7, ending)])));
            var first = new NormalizedFact(2, "nomination", "affirme", holder,
                "ministre déléguée " + firstRemit + " auprès de la ministre des cartes fictives", Appuis: [1],
                Qualite: quality, Portee: firstOffice, Objet: firstRemit);
            // La seconde proposition emprunte la fonction d’un autre alinéa.
            var second = new NormalizedFact(3, "nomination", "affirme", holder, firstRole);
            var normalized = string.Join('\n', JsonSerializer.Serialize(first, JsonSerializerOptions.Web),
                JsonSerializer.Serialize(second, JsonSerializerOptions.Web),
                JsonSerializer.Serialize(new NormalizedFact(4, "fin_fonctions", "affirme", holder, endRole), JsonSerializerOptions.Web));
            var reviewedPassages = new List<int>();
            using var transport = ReadingReplies(raw, normalized, input =>
            {
                Assert.Equal([title, .. lines], input.GetProperty("passages").Deserialize<string[]>()!);
                var question = input.GetProperty("proposition");
                Assert.Equal("nomination", question.GetProperty("nature").GetString());
                Assert.Equal(holder, question.GetProperty("titulaire").GetString());
                Assert.False(question.TryGetProperty("fonction", out _));
                var passage = question.GetProperty("passage").GetInt32();
                reviewedPassages.Add(passage);
                return passage switch
                {
                    4 => new(holder, "confirmed", firstEvidence, 4, Objet: firstRemit, Portee: firstOffice,
                        Fonction: firstRole, Qualite: quality, Accord: "ministre déléguée"),
                    6 => new(holder, "confirmed", secondEvidence, 6, Objet: secondRemit, Portee: secondOffice,
                        Fonction: secondRole, Qualite: quality, Accord: "ministre déléguée"),
                    7 => new(holder, "unknown", [], 7),
                    _ => throw new InvalidOperationException("La vérification ne vise pas un alinéa personnel.")
                };
            }, DecisionReview.AppointmentInstructions);
            using var http = new HttpClient(transport);
            using var catalogue = new StockCatalogue();
            var (service, config, luna) = AuthorizedStock(dataSource, catalogue, http, snapshot.Document.Sha256);
            var projection = new IdentityProjection(dataSource);
            var result = await ReadWithBatchAsync(dataSource, service, config, luna, snapshot);
            Assert.Equal("accepted", result.Outcome);
            Assert.Equal(5, transport.Calls);
            Assert.Equal([4, 6, 7], reviewedPassages.Order());
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision), default);

            const string decisions = """
                SELECT subject_name, extracted_role_title, excerpt, context_excerpt FROM read_model.jorf_decision
                WHERE article_id = @SecondArticle AND decision_kind = 'nomination'
                """;
            var published = await db.QuerySingleAsync<(string Holder, string Role, string Excerpt, string Context)>(
                decisions, new { SecondArticle });
            Assert.Equal((holder, firstRole, firstLine), (published.Holder, published.Role, published.Excerpt));
            Assert.Contains(heading, published.Context);
            Assert.Contains(firstOffice, published.Context);
            Assert.DoesNotContain(secondOffice, published.Context);
            Assert.Equal(endRole, await db.QuerySingleAsync<string>("""
                SELECT extracted_role_title FROM read_model.jorf_decision
                WHERE article_id = @SecondArticle AND decision_kind = 'fin_fonctions'
                """, new { SecondArticle }));

            Assert.Equal("unchanged", (await service.ImportSnapshotAsync(snapshot, default)).Outcome);
            Assert.Equal(5, transport.Calls);
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.document_analysis_binding b SET withdrawn_at = statement_timestamp()
                FROM ingestion.nominal_decision_observation n
                WHERE b.binding_id = n.review_binding_id AND n.batch_id = @BatchId AND n.article_id = @SecondArticle
                """, new { result.BatchId, SecondArticle }));
            Assert.Empty(await db.QueryAsync(decisions, new { SecondArticle }));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Empty(await db.QueryAsync(decisions, new { SecondArticle }));
        });

    [PostgreSqlFact]
    public Task LeRefusDUneNominationSousUneTutelleConserveLaNominationSousLAutre() =>
        VerifierLesRetraitsAsync(lectures: true, retard: true);

    [PostgreSqlFact]
    public async Task LeRefusAmbiguConserveLesDeuxNominationsNativesQuelQueSoitLeurOrdre()
    {
        await VerifierLesRetraitsAsync(lectures: false, retard: true);
        await VerifierLesRetraitsAsync(lectures: false, retard: false);
    }

    [PostgreSqlFact]
    public Task LeRefusDUneNominationPourUnePeriodeConserveLaNominationPourLAutre() =>
        VerifierLesPeriodesAsync(chapeauCommun: true);

    [PostgreSqlFact]
    public Task LeRefusDUneNominationPourUnePeriodeDistingueLaMemeDatePourUnTiers() =>
        VerifierLesPeriodesAsync(chapeauCommun: false);

    [PostgreSqlFact]
    public async Task LeRefusDUneAttributionConserveLAutreSurLaMemeLigne()
    {
        await VerifierLesAttributionsAsync(refusEnPremier: false);
        await VerifierLesAttributionsAsync(refusEnPremier: true);
        await VerifierLesAttributionsAsync(refusEnPremier: false, refusCourt: true);
    }

    private static Task VerifierLesAttributionsAsync(bool refusEnPremier, bool refusCourt = false) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Lison Nomfictive";
            const string title = "Décret du 28 octobre 2026 relatif à la composition du Gouvernement";
            const string quality = "ministre déléguée";
            const string office = "auprès de la ministre des cartes";
            const string heading = $"Est nommée {quality} {office} :";
            const string remit = "directrice des plans";
            const string other = "déléguée aux archives";
            const string member = $"Mme {holder}, {remit} et {other}.";
            const string role = $"{quality} {office}, {remit}";
            const string firstDenial = $"La nomination comme {remit} est annulée.";
            const string secondRole = $"{quality} {office}, {other}";
            const string context = "Pour la conservation des documents :";
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = [context, heading, member, firstDenial]
            };
            var stock = Stock('a');
            var act = stock.Acts.Single();
            act = act with { Title = title, Facts = [act.Facts[0]], Readings = [article] };
            stock = stock with { Acts = [act] };
            using var catalogue = new StockCatalogue();
            var projection = new IdentityProjection(dataSource);
            var initial = await JorfStock.AcceptAsync(dataSource, stock, default);
            Assert.Equal("accepted", initial.Outcome);
            var batch = initial.BatchId!.Value;
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, "jorf", initial.Revision), default);
            var positive = new NormalizedFact(1, "nomination", "affirme", holder, role,
                Qualite: quality, Portee: office, Objet: remit);

            var sibling = await Read(stock, batch, article with { Segments = [context, heading, member] },
                positive with { Fonction = secondRole, Objet = other },
                new(holder, "confirmed", [new(2, context), new(3, heading), new(4, member)], 4,
                    Objet: other, Portee: office, Fonction: secondRole, Qualite: quality));
            Assert.Equal("accepted", sibling.Outcome);
            var receipt = ObservationBatchAccepted.Create(sibling.BatchId!.Value, "jorf", sibling.Revision);
            await projection.ProjectAsync(receipt, default);
            var preserved = Assert.Single(await Published());
            Assert.Equal((secondRole, member, context + "\n" + heading), (preserved.Role, preserved.Quote, preserved.Context));

            if (refusEnPremier)
                await Deny();
            var confirmed = await Read(stock, batch, article with { Segments = [heading, member] }, positive,
                new(holder, "confirmed", [new(2, heading), new(3, member)], 3,
                    Objet: "des plans", Portee: office, Fonction: role, Qualite: quality));
            if (refusEnPremier)
                Assert.Equal("withdrawn", confirmed.Outcome);
            else
            {
                Assert.Equal("accepted", confirmed.Outcome);
                receipt = ObservationBatchAccepted.Create(confirmed.BatchId!.Value, "jorf", confirmed.Revision);
                await projection.ProjectAsync(receipt, default);
                var target = Assert.Single(await Published(), d => d.Role == role);
                Assert.NotEqual(preserved.Key, target.Key);
                Assert.Equal((member, heading), (target.Quote, target.Context));
                Assert.Equal((remit, "des plans"), await db.QuerySingleAsync<(string, string)>("""
                    SELECT substring(n.excerpt FROM lower(n.assignment_span) FOR upper(n.assignment_span) - lower(n.assignment_span)),
                           a.anchored_facts->0->>'objet'
                    FROM ingestion.nominal_decision_observation n
                    JOIN knowledge.document_analysis_binding b ON b.binding_id = n.review_binding_id
                    JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                    WHERE n.observation_id = @Id
                    """, new { target.Id }));
                // A receipt admitted before the migration has only the two
                // original answers. Its already recorded denial must also apply.
                await db.ExecuteAsync("""
                    UPDATE ingestion.nominal_decision_observation SET assignment_span = NULL WHERE observation_id = @Id
                    """, new { target.Id });
                if (!refusCourt)
                {
                    await Deny();
                    Assert.Contains(target, await Published());
                }
                await OfficialAppointmentRecovery.ApplyAsync(dataSource, default);
                await OfficialAppointmentRecovery.ApplyAsync(dataSource, default);
                if (refusCourt)
                    await Deny();
            }
            Assert.Equal([preserved], await Published());
            await projection.ProjectAsync(receipt, default);
            Assert.Equal([preserved], await Published());
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal([preserved], await Published());

            Task<IEnumerable<(long Id, string Key, string Role, string Quote, string Context)>> Published() =>
                db.QueryAsync<(long, string, string, string, string)>("""
                    SELECT observation_id, external_id, extracted_role_title, excerpt, context_excerpt
                    FROM read_model.jorf_decision
                    WHERE article_id = @SecondArticle AND decision_kind = 'nomination'
                    """, new { SecondArticle });

            async Task Deny()
            {
                var assignment = refusCourt ? "des plans" : remit;
                var result = await Read(stock, batch, article with { Segments = [heading, member, firstDenial] },
                    positive with { Modalite = "nie", Objet = assignment },
                    new(holder, "contradicted", [new(2, heading), new(3, member), new(4, firstDenial)], 3,
                        Objet: assignment, Portee: office, Negation: firstDenial, Qualite: quality));
                Assert.Equal(("unchanged", batch), (result.Outcome, result.BatchId));
            }

            async Task<SnapshotResult> Read(JorfSnapshot source, Guid batch, JorfArticleScope scope,
                NormalizedFact fact, DecisionReview review)
            {
                var selected = source with { Acts = [act with { Facts = [], Readings = [scope] }] };
                using var replies = ReadingReplies(JsonSerializer.Serialize(new RawFact(review.Negation ?? member, review.Preuves)),
                    JsonSerializer.Serialize(fact, JsonSerializerOptions.Web), _ => review, DecisionReview.AppointmentInstructions);
                using var client = new HttpClient(replies);
                var (reader, config, luna) = AuthorizedStock(dataSource, catalogue, client, source.Document.Sha256);
                var result = await ReadWithBatchAsync(dataSource, reader, config, luna, selected, (batch, [SecondArticle]));
                Assert.Equal(3, replies.Calls);
                return result;
            }
        });

    private static Task VerifierLesPeriodesAsync(bool chapeauCommun) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Lison Nomfictive";
            const string title = "Décret du 28 octobre 2026 relatif à la composition du Gouvernement";
            const string quality = "ministres délégués";
            const string office = "auprès de la ministre des cartes";
            const string heading = $"Sont nommés {quality} {office} :";
            const string remit = "chargée des plans";
            const string role = $"ministre déléguée {office}, {remit}";
            const string member = $"Mme {holder}, {remit}.";
            const string firstTiming = "La nomination suivante prend effet le 9 novembre 2026.";
            const string secondTiming = "La nomination suivante prend effet le 10 novembre 2026.";
            const string ambiguous = "La nomination est annulée.";
            const string targeted = "La nomination prenant effet le 9 novembre 2026 est annulée.";
            var firstDate = new CitedDate("9 novembre 2026", "2026-11-09");
            var secondDate = chapeauCommun ? new CitedDate("10 novembre 2026", "2026-11-10") : null;
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = chapeauCommun
                    ? [heading, firstTiming, member, secondTiming, member]
                    : [heading, firstTiming, member, heading, secondTiming, member, heading, firstTiming, "Mme Elsa Nomfictive, chargée des arts."]
            };
            var stock = Stock('a');
            var act = stock.Acts.Single();
            act = act with { Title = title, Facts = [act.Facts[0]], Readings = [article] };
            stock = stock with { Acts = [act] };
            using var catalogue = new StockCatalogue();
            var projection = new IdentityProjection(dataSource);
            var initial = await JorfStock.AcceptAsync(dataSource, stock, default);
            Assert.Equal("accepted", initial.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(initial.BatchId!.Value, "jorf", initial.Revision), default);

            Task<IEnumerable<(string Holder, string Role, string Excerpt, string? Date, string Context)>> Published() => db.QueryAsync<
                (string, string, string, string?, string)>("""
                SELECT DISTINCT subject_name, coalesce(extracted_role_title, government_role), excerpt, effective_on::text, context_excerpt
                FROM read_model.jorf_decision
                WHERE article_id = @SecondArticle AND decision_kind = 'nomination' ORDER BY effective_on::text
                """, new { SecondArticle });
            Task<IEnumerable<(string? Date, int Total, int Reviewed)>> Supports() => db.QueryAsync<(string?, int, int)>("""
                SELECT n.effective_on::text, count(*)::int, count(DISTINCT n.review_binding_id)::int
                FROM ingestion.nominal_decision_observation n
                JOIN ingestion.public_observation p ON p.id = n.observation_id
                WHERE n.article_id = @SecondArticle
                GROUP BY n.effective_on ORDER BY n.effective_on
                """, new { SecondArticle });
            var firstDecision = (holder, role, member, firstDate.Valeur!, heading + "\n" + firstTiming);
            var secondDecision = (holder, role, member, secondDate?.Valeur, chapeauCommun ? heading + "\n" + secondTiming : heading);
            var receipt = await Confirm(article with { Segments = [heading, firstTiming, member] },
                [new(2, heading), new(3, firstTiming), new(4, member)], firstDate);
            Assert.Equal([firstDecision], await Published());
            // A reading citing just the repeated heading and clause cannot identify a period.
            await Confirm(article, chapeauCommun
                ? [new(2, heading), new(5, secondTiming), new(6, member)]
                : [new(5, heading), new(7, member)], secondDate);
            Assert.Equal([firstDecision, secondDecision], await Published());
            Assert.Equal([(firstDate.Valeur!, 1, 1), (secondDate?.Valeur, 1, 1)], await Supports());

            var complete = article with { Segments = [.. article.Segments, ambiguous, targeted] };
            var next = Stock('c', 10) with { Acts = [act with { Readings = [complete] }] };
            var baseline = await JorfStock.AcceptAsync(dataSource, next, default);
            Assert.Equal("accepted", baseline.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(baseline.BatchId!.Value, "jorf", baseline.Revision), default);
            // The date is in the input, but the first refusal does not cite it.
            await Deny(ambiguous, citeDate: false);
            Assert.Equal([firstDecision, secondDecision], await Published());
            Assert.Equal([(firstDate.Valeur!, 1, 1), (secondDate?.Valeur, 1, 1)], await Supports());

            var earlier = Stock('b', 9);
            var native = JorfConnector.ReviewedDecision(article, 2, holder, firstDate.Valeur, [0, 1, 2],
                new Dictionary<string, string>(), role) with
            { GovernmentRole = role, ExtractedRoleTitle = null };
            await AcceptAndProjectAsync(dataSource, projection, earlier with
            {
                Stock = earlier.Stock! with { Selector = "stock:2026", Start = new DateOnly(2026, 1, 1) },
                Acts = [act with { Facts = [native] }]
            });
            Assert.Equal([(firstDate.Valeur!, 2, 1), (secondDate?.Valeur, 1, 1)], await Supports());
            Assert.Equal([firstDecision, secondDecision], await Published());
            await Deny(targeted, citeDate: true);
            Assert.Equal([secondDecision], await Published());
            Assert.Equal([(secondDate?.Valeur, 1, 1)], await Supports());
            await projection.ProjectAsync(receipt, default);
            Assert.Equal([secondDecision], await Published());
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal([secondDecision], await Published());
            Assert.Equal([(secondDate?.Valeur, 1, 1)], await Supports());

            async Task<ObservationBatchAccepted> Confirm(JorfArticleScope scope, RawCitation[] proof, CitedDate? date)
            {
                var selected = stock with { Acts = [act with { Facts = [], Readings = [scope] }] };
                using var replies = ReadingReplies(JsonSerializer.Serialize(new RawFact(member, proof)),
                    JsonSerializer.Serialize(new NormalizedFact(1, "nomination", "affirme", holder, role, Date: date), JsonSerializerOptions.Web),
                    _ => new(holder, "confirmed", proof, proof[^1].Passage, Objet: remit,
                        Portee: office, Date: date, Fonction: role, Qualite: quality, Accord: "ministre déléguée"), DecisionReview.PersonalInstructions);
                using var client = new HttpClient(replies);
                var (reader, config, luna) = AuthorizedStock(dataSource, catalogue, client, stock.Document.Sha256);
                var result = await ReadWithBatchAsync(dataSource, reader, config, luna, selected, (initial.BatchId.Value, [SecondArticle]));
                Assert.Equal("accepted", result.Outcome);
                Assert.Equal(3, replies.Calls);
                var message = ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision);
                await projection.ProjectAsync(message, default);
                return message;
            }

            async Task Deny(string denial, bool citeDate)
            {
                string[] segments = [heading, firstTiming, member, denial];
                var selected = next with { Acts = [act with { Facts = [], Readings = [article with { Segments = segments }] }] };
                var proof = segments.Select((segment, i) => new RawCitation(i + 2, segment))
                    .Where(c => citeDate || c.Passage != 3).ToArray();
                using var replies = ReadingReplies(JsonSerializer.Serialize(new RawFact(denial, proof)),
                    JsonSerializer.Serialize(new NormalizedFact(1, "nomination", "nie", holder, Organisme: office), JsonSerializerOptions.Web),
                    _ => new(holder, "contradicted", proof, segments.Length, Objet: remit,
                        Portee: office, Negation: denial, Qualite: quality), DecisionReview.AppointmentInstructions);
                using var client = new HttpClient(replies);
                var (reader, config, luna) = AuthorizedStock(dataSource, catalogue, client, next.Document.Sha256);
                var result = await ReadWithBatchAsync(dataSource, reader, config, luna, selected, (baseline.BatchId.Value, [SecondArticle]));
                Assert.Equal(("unchanged", baseline.BatchId), (result.Outcome, result.BatchId));
                Assert.Equal(3, replies.Calls);
            }
        });

    private static Task VerifierLesRetraitsAsync(bool lectures, bool retard) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Lison Nomfictive";
            const string title = "Décret du 28 octobre 2026 relatif à la composition du Gouvernement";
            const string quality = "ministres délégués";
            const string heading = $"Sont nommés {quality} :";
            const string firstOffice = "auprès de la ministre des cartes";
            const string firstHeading = $"Sont nommés {quality} {firstOffice} :";
            const string timing = "La nomination suivante prend effet le 9 novembre 2026.";
            const string secondOffice = "Auprès du ministre des ateliers";
            const string intervening = "Les attributions sont précisées par décret.";
            const string remit = "chargée des plans";
            const string member = $"Mme {holder}, {remit}.";
            const string firstRole = "ministre déléguée auprès de la ministre des cartes, " + remit;
            const string secondRole = "ministre déléguée auprès du ministre des ateliers, " + remit;
            const string ambiguous = "La nomination est annulée.";
            const string firstDenial = "La nomination auprès de la ministre des cartes est annulée.";
            const string secondDenial = "La nomination auprès du ministre des ateliers est annulée.";
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = "article.xml",
                Title = title,
                Segments = [timing, firstHeading, member, heading, secondOffice + " :", intervening, member]
            };
            JorfFact Native(int index, string role) =>
                JorfConnector.ReviewedDecision(article, index, holder, null, index == 2 ? [1, 2] : [3, 4, 6],
                    new Dictionary<string, string>(), role) with
                { GovernmentRole = role, ExtractedRoleTitle = null };

            var stock = Stock('a');
            var act = stock.Acts.Single();
            act = act with { Title = title, Facts = [act.Facts[0]], Readings = [article] };
            stock = stock with { Acts = [act] };

            using var catalogue = new StockCatalogue();
            var projection = new IdentityProjection(dataSource);
            Task<IEnumerable<(string Holder, string Role, string Excerpt, string Context)>> Published() => db.QueryAsync<
                (string, string, string, string)>("""
                SELECT DISTINCT subject_name, coalesce(extracted_role_title, government_role) AS role, excerpt, context_excerpt
                FROM read_model.jorf_decision
                WHERE article_id = @SecondArticle AND decision_kind = 'nomination' ORDER BY role, context_excerpt
                """, new { SecondArticle });
            var firstNative = (holder, firstRole, member, firstHeading);
            var firstDecision = lectures ? (holder, firstRole, member, timing + "\n" + firstHeading) : firstNative;
            var secondDecision = (holder, secondRole, member, heading + "\n" + secondOffice + " :");
            if (lectures)
            {
                var date = new CitedDate("9 novembre 2026", "2026-11-09");
                RawCitation[] firstEvidence = [new(2, timing), new(3, firstHeading), new(4, member)];
                RawCitation[] secondEvidence = [new(5, heading), new(6, secondOffice + " :"), new(8, member)];
                var raw = string.Join('\n', JsonSerializer.Serialize(new RawFact(member, firstEvidence)),
                    JsonSerializer.Serialize(new RawFact(member, secondEvidence)));
                var first = new NormalizedFact(1, "nomination", "affirme", holder, firstRole, Date: date, Qualite: quality, Portee: firstOffice,
                    Objet: remit);
                var other = first with { N = 2, Date = null, Fonction = secondRole, Portee = secondOffice };
                var normalized = string.Join('\n', JsonSerializer.Serialize(first, JsonSerializerOptions.Web),
                    JsonSerializer.Serialize(other, JsonSerializerOptions.Web));
                using var initialReplies = ReadingReplies(raw, normalized,
                    input => input.GetProperty("proposition").GetProperty("passage").GetInt32() switch
                    {
                        4 => new(holder, "confirmed", firstEvidence, 4, Date: date, Objet: remit, Portee: firstOffice, Fonction: firstRole, Qualite: quality, Accord: "ministre déléguée"),
                        8 => new(holder, "confirmed", secondEvidence, 8, Objet: remit, Portee: secondOffice, Fonction: secondRole, Qualite: quality, Accord: "ministre déléguée"),
                        _ => throw new InvalidOperationException("La vérification ne vise pas un alinéa personnel.")
                    }, DecisionReview.PersonalInstructions);
                using var http = new HttpClient(initialReplies);
                var (service, config, luna) = AuthorizedStock(dataSource, catalogue, http, stock.Document.Sha256);
                var imported = await ReadWithBatchAsync(dataSource, service, config, luna, stock);
                Assert.Equal("accepted", imported.Outcome);
                Assert.Equal(4, initialReplies.Calls);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(imported.BatchId!.Value, "jorf", imported.Revision), default);
                Assert.Equal([firstDecision, secondDecision], await Published());
            }

            var annual = Stock('b', 9);
            Task ReceiveEarlierAsync() => AcceptAndProjectAsync(dataSource, projection, annual with
            {
                Stock = annual.Stock! with { Selector = "stock:2026", Start = new DateOnly(2026, 1, 1) },
                Acts = [act with { Facts = [Native(2, firstRole)] }]
            });
            if (!retard)
                await ReceiveEarlierAsync();

            var second = act with { Facts = [Native(6, secondRole)] };
            var complete = article with { Segments = [.. article.Segments, ambiguous, firstDenial, secondDenial] };
            var next = Stock('c', 10) with { Acts = [second with { Readings = [complete] }] };
            var baseline = await JorfStock.AcceptAsync(dataSource, next, default);
            Assert.Equal("accepted", baseline.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(baseline.BatchId!.Value, "jorf", baseline.Revision), default);

            Task<(int Native, int Reviewed)> Supports() => db.QuerySingleAsync<(int, int)>("""
                SELECT count(n.government_role)::int, count(n.review_binding_id)::int
                FROM ingestion.nominal_decision_observation n
                JOIN ingestion.public_observation p ON p.id = n.observation_id
                WHERE n.article_id = @SecondArticle AND n.government_capacity = 'member'
                """, new { SecondArticle });
            var known = lectures || !retard ? new[] { firstDecision, secondDecision } : [secondDecision];
            var before = (Native: retard ? 1 : 2, Reviewed: lectures ? 2 : 0);
            Assert.Equal(known, await Published());
            Assert.Equal(before, await Supports());
            await Deny([member, ambiguous]);
            Assert.Equal(before, await Supports());
            Assert.Equal(known, await Published());

            if (retard)
                await ReceiveEarlierAsync();
            Assert.Equal((2, before.Reviewed), await Supports());
            Assert.True(await projection.RebuildAsync("jorf", default));
            var remaining = lectures ? new[] { firstDecision, firstNative } : [firstNative];
            Assert.Equal([.. remaining, secondDecision], await Published());

            await Deny([heading, secondOffice + " :", intervening, member, secondDenial], "ministre des ateliers", quality);
            Assert.Equal((1, lectures ? 1 : 0), await Supports());
            Assert.Equal(remaining, await Published());
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(remaining, await Published());

            // The same quoted heading attests both the authority and the quality.
            await Deny([firstHeading, member, firstDenial], firstOffice);
            Assert.Equal((0, 0), await Supports());
            Assert.Empty(await Published());
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Empty(await Published());

            async Task Deny(string[] segments, string? citedOffice = null, string? citedQuality = null)
            {
                var denial = segments[^1];
                var partialArticle = article with { Segments = segments };
                var selected = next with { Acts = [act with { Facts = [], Readings = [partialArticle] }] };
                var proof = segments.Select((segment, i) => new RawCitation(i + 2, segment)).ToArray();
                using var replies = ReadingReplies(JsonSerializer.Serialize(new RawFact(denial, proof)),
                    JsonSerializer.Serialize(new NormalizedFact(1, "nomination", "nie", holder, Organisme: citedOffice), JsonSerializerOptions.Web),
                    _ => new(holder, "contradicted", proof, segments.Length, Objet: remit,
                        Portee: citedOffice, Negation: denial, Qualite: citedQuality), DecisionReview.AppointmentInstructions);
                using var client = new HttpClient(replies);
                var (reader, config, luna) = AuthorizedStock(dataSource, catalogue, client, next.Document.Sha256);
                var result = await ReadWithBatchAsync(dataSource, reader, config, luna, selected, (baseline.BatchId.Value, [SecondArticle]));
                Assert.Equal(("unchanged", baseline.BatchId), (result.Outcome, result.BatchId));
                Assert.Equal(3, replies.Calls);
            }
        });

    [PostgreSqlFact]
    public Task LeStockPublieSeulementLaNominationAttribueeParLaLectureAutorisee() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Camille Casdémonstratif";
            const string role = "responsable de la coordination";
            const string effective = "2026-11-03";
            const string appointment = $"Mme {holder} est nommée {role}, à compter du 3 novembre 2026.";
            const string otherAppointment = "Mme Ariane Casinventé, juriste, quitte son poste. Mme Lou Casfictif, ingénieure, est nommée responsable du suivi.";
            var snapshot = Stock('a');
            var act = snapshot.Acts.Single();
            var native = act.Facts[0];
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = $"jorf/arti/JORF/ARTI/99/00/00/00/03/{SecondArticle}.xml",
                Title = act.Title,
                Segments = [appointment, otherAppointment]
            };
            snapshot = snapshot with { Acts = [act with { Facts = [native], Readings = [article] }] };
            var raw = new RawFact("Nomination à la coordination", [new(2, appointment)]);
            var rawOther = new RawFact("Nomination au suivi", [new(3, otherAppointment)]);
            var nomination = new NormalizedFact(1, "nomination", "affirme", holder, role,
                Date: new("3 novembre 2026", effective));
            var wrongHolder = new NormalizedFact(2, "nomination", "affirme", "Ariane Casinventé", "responsable du suivi");
            using var transport = new BatchReplies(null,
                JsonSerializer.Serialize(raw) + "\n" + JsonSerializer.Serialize(rawOther),
                JsonSerializer.Serialize(nomination, JsonSerializerOptions.Web) + "\n" +
                    JsonSerializer.Serialize(wrongHolder, JsonSerializerOptions.Web))
            { Refusal = HttpStatusCode.TooManyRequests };
            using var client = new HttpClient(transport);
            var luna = new LunaResponses(client, "test", "qualification", europe: false);
            var configuration = Grant(luna, new string('b', 64));
            using var catalogue = new StockCatalogue();
            var stock = new JorfStock(dataSource, new JorfConnector(catalogue, TimeProvider.System),
                new JorfCatalogueReader(catalogue), configuration, new DocumentExtraction(dataSource, luna));
            var projection = new IdentityProjection(dataSource);
            var expectedNative = (FirstArticle, native.PersonName, native.Kind, native.Excerpt, native.EffectiveAt, native.ExtractedRoleTitle);
            (string, string, string, string, string?, string?) expectedReading =
                (SecondArticle, holder, "nomination", appointment, effective, role);

            async Task Project(SnapshotResult result)
            {
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision), default);
            }

            Task<IEnumerable<(string, string, string, string, string?, string?)>> Decisions() => db.QueryAsync<
                (string, string, string, string, string?, string?)>("""
                SELECT article_id, subject_name, decision_kind, excerpt, effective_on::text, extracted_role_title
                FROM read_model.jorf_decision ORDER BY article_id
                """);

            var baseline = await stock.ImportSnapshotAsync(snapshot, default);
            await Project(baseline);
            Assert.Equal(0, transport.Calls);
            Assert.Equal([expectedNative], await Decisions());

            configuration[JorfStock.Authorizations + ":0:Sha256"] = snapshot.Document.Sha256;
            var selection = (baseline.BatchId!.Value, new[] { SecondArticle });
            await Assert.ThrowsAsync<InvalidDataException>(() => stock.ImportSnapshotAsync(
                snapshot with { Document = snapshot.Document with { Url = "https://example.test/other" } }, default, selection));
            Assert.Equal(0, transport.Calls);

            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(snapshot, default)).Outcome);
            Assert.Equal(0, transport.Calls);

            configuration["Canonical:DocumentAnalysis:Region"] = "Global";
            configuration["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(snapshot, default)).Outcome);
            Assert.Equal(0, transport.Calls);
            var source = JorfReading.BatchSource(dataSource, configuration);
            Task<SnapshotResult?> Resume() => JorfReading.ResumeAsync(dataSource, configuration, new DocumentExtraction(dataSource, luna),
                [SecondArticle], default);
            await BatchReplies.DrainAsync(dataSource, luna, source);
            Assert.Equal(1, transport.Calls);
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() WHERE outcome = 'rate-limited';
                UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = statement_timestamp() WHERE provider = 'document-facts';
                """);
            Assert.Null(await Resume());
            await BatchReplies.DrainAsync(dataSource, luna, source);
            Assert.Equal(2, transport.Calls);
            configuration[JorfStock.Authorizations + ":0:MayUpload"] = "false";
            Assert.Null(await Resume());
            Assert.False(await BatchReplies.DrainAsync(dataSource, luna, source));
            Assert.Equal(2, transport.Calls);
            configuration[JorfStock.Authorizations + ":0:MayUpload"] = "true";
            Assert.Null(await Resume());
            await BatchReplies.DrainAsync(dataSource, luna, source);
            var resumed = await Resume();
            await Project(Assert.IsType<SnapshotResult>(resumed));
            Assert.Equal(3, transport.Calls);
            Assert.Equal([expectedNative, expectedReading], await Decisions());

            configuration["Canonical:DocumentAnalysis:Region"] = null;
            configuration["Canonical:DocumentAnalysis:ProjectId"] = null;
            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(snapshot, default)).Outcome);

            var repeated = await stock.ImportSnapshotAsync(snapshot, default, selection);
            Assert.Equal(("unchanged", resumed!.BatchId, resumed.Revision),
                (repeated.Outcome, repeated.BatchId, repeated.Revision));

            // A second edition can reuse the same answers. Losing eligibility before
            // projection of that edition must leave the published evidence intact.
            var annual = snapshot with
            {
                Stock = snapshot.Stock! with { Selector = "stock:2026", Start = new DateOnly(2026, 1, 1) }
            };
            var pending = await stock.ImportSnapshotAsync(annual, default);
            Assert.Equal(3, transport.Calls);
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET outcome = NULL
                WHERE kind = 'document-facts' AND outcome = 'documented' AND input_revision = (
                    SELECT max(id) FROM ingestion.document WHERE version LIKE 'article:%')
                """));
            await Project(pending);
            Assert.Equal([expectedNative, expectedReading], await Decisions());

            var readingKey = await db.QuerySingleAsync<string>("""
                SELECT external_id FROM ingestion.document WHERE analysis_input ->> 'ArticleId' = @SecondArticle
                ORDER BY id LIMIT 1
                """, new { SecondArticle });
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", readingKey, default);
            Assert.Equal([expectedNative], await Decisions());
        });

    [PostgreSqlFact]
    public Task LaQuotidiennePasseAvantLeStockEtReprendSaLectureParLot() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Camille Casdémonstratif";
            const string role = "responsable de la coordination";
            const string line = $"Mme {holder} est nommée {role}.";
            var snapshot = Stock('a');
            var act = snapshot.Acts.Single();
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 9))
            {
                Path = "article.xml",
                Title = act.Title,
                Segments = [line]
            };
            var stockArticle = article with { PublishedOn = new(2026, 11, 2), Segments = ["Article préexistant."] };
            snapshot = snapshot with { Acts = [act with { Facts = [act.Facts[0]], Readings = [stockArticle] }] };
            var daily = Daily('b', 9) with
            {
                Acts = [act with { PublishedAt = "2026-11-09", Facts = [], Readings = [article] }],
                ReplacedArticles = [article]
            };
            var projection = new IdentityProjection(dataSource);
            await AcceptAndProjectAsync(dataSource, projection, snapshot);
            Assert.True(JorfConnector.TryDailyEditionOrder(daily.Document.ExternalId, out var edition));
            await db.ExecuteAsync("""
                INSERT INTO ingestion.collection_jorf_daily_issue(archive, edition_order, outcome)
                VALUES (@ExternalId, @edition, 'announced')
                """, new { daily.Document.ExternalId, edition });

            using var transport = new BatchReplies(JsonSerializer.Serialize(new RawFact("Nomination", [new(2, line)])),
                JsonSerializer.Serialize(new NormalizedFact(1, "nomination", "affirme", holder, role), JsonSerializerOptions.Web));
            using var http = new HttpClient(transport);
            using var catalogue = new StockCatalogue();
            var (stock, configuration, luna) = AuthorizedStock(dataSource, catalogue, http, snapshot.Document.Sha256);
            var extraction = new DocumentExtraction(dataSource, luna);
            var source = JorfReading.BatchSource(dataSource, configuration);
            const string grant = JorfStock.Authorizations + ":1:";
            configuration[grant + "Id"] = SecondArticle;
            configuration[grant + "Sha256"] = daily.Document.Sha256;
            configuration[grant + "Destination"] = luna.Destination;
            configuration[grant + "Reference"] = "qualification-quotidienne";
            configuration[grant + "MayPublish"] = "true";

            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(snapshot, default)).Outcome);
            Assert.Empty(await extraction.FollowAsync([source], default));
            const string attempts = "SELECT count(*) FROM knowledge.document_analysis_attempt";
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(attempts));
            configuration[JorfStock.Authorizations + ":0:MayUpload"] = "false";

            var baseline = await stock.ImportSnapshotAsync(daily, default);
            Assert.Equal("accepted", baseline.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(baseline.BatchId!.Value, "jorf", baseline.Revision), default);
            Assert.Empty(await extraction.FollowAsync([source], default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(attempts));
            Assert.Equal(0, transport.Calls);

            configuration[grant + "MayUpload"] = "true";
            Assert.Empty(await extraction.FollowAsync([source], default));
            Assert.Equal(1, await db.QuerySingleAsync<int>("""
                SELECT q.priority FROM knowledge.enrichment_request q
                JOIN knowledge.document_analysis_attempt a ON a.id::text = q.continuation
                WHERE q.kind = 'document-facts' AND a.status = 'submission_started'
                """));
            Assert.True(await BatchReplies.DrainAsync(dataSource, luna, source));
            Assert.Empty(await extraction.FollowAsync([source], default));
            Assert.True(await BatchReplies.DrainAsync(dataSource, luna, source));
            var resumed = Assert.Single(await extraction.FollowAsync([source], default));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(resumed.BatchId!.Value, "jorf", resumed.Revision), default);
            Assert.Equal((holder, role, daily.Document.ExternalId), await db.QuerySingleAsync<(string, string, string)>("""
                SELECT subject_name, extracted_role_title, document_key FROM read_model.jorf_decision
                WHERE article_id = @SecondArticle
                """, new { SecondArticle }));
            Assert.Equal(2, transport.Calls);
            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(daily, default)).Outcome);
            Assert.Empty(await extraction.FollowAsync([source], default));
            Assert.Equal(2, transport.Calls);
        });

    [PostgreSqlFact]
    public Task LeStockDifferePublieLaNominationSigneeEtRejoueSansNouvelleDepense() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Camille Casdémonstratif";
            const string role = "Conseillère aux archives";
            const string heading = "Sont nommés au cabinet du Premier ministre :";
            const string appointment = $"{role} : Mme {holder}, à compter du 3 novembre 2026.";
            const string effective = "2026-11-03";
            const string signature = "Fait le 28 octobre 2026.\nNestor Casimaginaire";
            const string title = "Arrêté du 28 octobre 2026 relatif à la composition du cabinet du Premier ministre";
            const string version = $"jorf/global/texte/version/JORF/TEXT/99/00/00/00/01/{TextId}.xml";
            var snapshot = Stock('a');
            var act = snapshot.Acts.Single();
            var native = act.Facts[0];
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = $"jorf/global/article/JORF/ARTI/99/00/00/00/03/{SecondArticle}.xml",
                Title = title,
                Segments = [heading, appointment],
                Issuer = new("Le Premier ministre,", $"{version} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({TextId})",
                    signature, $"{version} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({TextId})")
            };
            snapshot = snapshot with { Acts = [act with { Title = title, Nature = "ARRETE", Facts = [native], Readings = [article] }] };
            var raw = new RawFact("Nomination au cabinet", [new(2, heading), new(3, appointment)]);
            var normalized = new NormalizedFact(1, "nomination", "affirme", holder, role,
                Date: new("3 novembre 2026", effective));
            const string minutesSource = "minutes";
            const string minutesHeading = "Compte rendu du conseil fictif";
            const string minutesAppointment = $"Le conseil nomme Mme {holder} {role} à compter du 3 novembre 2026.";
            var minutesRaw = new RawFact("Nomination par le conseil", [new(1, minutesHeading), new(2, minutesAppointment)]);
            using var transport = new StockBatchReplies(JsonSerializer.Serialize(raw), JsonSerializer.Serialize(minutesRaw),
                JsonSerializer.Serialize(normalized, JsonSerializerOptions.Web), title, heading, minutesHeading);
            using var client = new HttpClient(transport);
            var luna = new LunaResponses(client, "test", "qualification", europe: false);
            var extraction = new DocumentExtraction(dataSource, luna);
            var configuration = Grant(luna, snapshot.Document.Sha256);
            configuration["Canonical:DocumentAnalysis:Region"] = "Global";
            configuration["Canonical:DocumentAnalysis:ProjectId"] = "qualification";
            configuration["Sync:Enabled"] = "true";
            configuration["Sync:Sources:jorf"] = "true";

            using var catalogue = new StockCatalogue();
            var stock = new JorfStock(dataSource, new JorfConnector(catalogue, TimeProvider.System),
                new JorfCatalogueReader(catalogue), configuration, extraction);
            var projection = new IdentityProjection(dataSource);
            async Task Project(SnapshotResult result)
            {
                Assert.Equal("accepted", result.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision), default);
            }

            const string reading = """
                SELECT subject_name, effective_on::text, extracted_role_title, cabinet_issuer ->> 'signatureExcerpt'
                FROM read_model.jorf_decision WHERE article_id = @SecondArticle
                """;

            var jorf = JorfReading.BatchSource(dataSource, configuration);
            var baseline = await stock.ImportSnapshotAsync(snapshot, default);
            Assert.Empty(await extraction.FollowAsync([jorf], default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.document_analysis_attempt"));
            await Project(baseline);
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() WHERE outcome = 'projection-pending'");
            var pending = await stock.ImportSnapshotAsync(snapshot, default, (baseline.BatchId!.Value, [FirstArticle, SecondArticle]));
            Assert.Equal(("unchanged", baseline.BatchId, baseline.Revision), (pending.Outcome, pending.BatchId, pending.Revision));
            Assert.Equal(0, transport.Calls);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.jorf_decision"));

            DocumentBatchSource[] sources = [jorf];
            var published = false;
            async Task Follow(ILogger? logger = null)
            {
                foreach (var resumed in await extraction.FollowAsync(sources, default, logger))
                {
                    Assert.False(published);
                    await Project(resumed);
                    published = true;
                }
            }

            async Task FollowUntil(Func<bool> ready)
            {
                for (var pass = 0; pass < 24 && !ready(); pass++)
                {
                    await db.ExecuteAsync("""
                        UPDATE knowledge.document_analysis_remote_batch
                        SET next_check_at = least(next_check_at, statement_timestamp())
                        WHERE phase <> 'done'
                        """);
                    await Follow();
                }
                Assert.True(ready());
            }

            await FollowUntil(() => transport.Calls == 1);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT blocked_until > statement_timestamp() + interval '59 minutes'
                FROM knowledge.enrichment_provider_cooldown WHERE provider = 'document-facts'
                """));
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() WHERE outcome = 'rate-limited'");
            Assert.Null(await new EnrichmentQueue(dataSource).ClaimAsync("document-facts", default));
            await db.ExecuteAsync("UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = statement_timestamp() WHERE provider = 'document-facts'");
            await Follow();

            async Task<DocumentApproval> Capture(string source, string[] passages)
            {
                var input = JsonSerializer.Serialize(new
                {
                    Contract = "document-v1",
                    Authorization = "qualification",
                    luna.Destination,
                    Passages = passages,
                    Groups = Array.Empty<string>(),
                    Aliases = new[] { "document:" + source }
                });
                await db.ExecuteAsync("""
                    INSERT INTO ingestion.source (key) VALUES (@source);
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at,
                        sha256, analysis_input)
                    VALUES (@source, @source, '1', 'conseil fictif', 'Compte rendu fictif', 'https://example.test/' || @source,
                        'test', statement_timestamp(), @digest, @input::jsonb)
                    """, new { source, input, digest = DocumentExtraction.Digest(input) });
                return await db.QuerySingleAsync<DocumentApproval>("""
                    SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
                    FROM ingestion.available_document_reading WHERE source = @source
                    """, new { source });
            }

            var minutes = await Capture(minutesSource, [minutesHeading, minutesAppointment]);
            var unknown = await Capture("unknown-document-source", ["Document sans droit de transfert."]);
            static bool Permitted() => true;
            foreach (var capture in new[] { minutes, unknown })
                Assert.Equal("BatchPending", (await extraction.ReadAsync(capture, Permitted, default,
                    requireCurrentEdition: false)).Outcome);

            var minutesResumed = false;
            sources = [jorf, new DocumentBatchSource(minutesSource, Permitted,
                (_, documents, _) =>
                {
                    Assert.Equal([minutes.DocumentId], documents);
                    return Task.FromResult(new HashSet<long>(documents));
                },
                async (reader, token) =>
                {
                    if (!minutesResumed && await reader.ReadAsync(minutes, Permitted, token,
                            requireCurrentEdition: false) is ("normalized", { } request))
                    {
                        Assert.Equal("normalized", await DocumentExtraction.ReconcileAsync(db, minutes, request, token));
                        minutesResumed = true;
                    }
                    return null;
                })];

            await FollowUntil(() => transport.Uploads.Count >= 2);
            Assert.Equal([false, true], transport.Uploads.Select(file => file.FromMinutes).Order());
            Assert.All(transport.Uploads, file => Assert.False(file.Normalization));
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT a.remote_batch_id IS NULL AND a.settled_cost_usd = 0 AND a.status = 'retryable_failure'
                FROM knowledge.document_analysis_attempt a
                JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
                WHERE b.input_document_id = @DocumentId
                """, unknown));

            await FollowUntil(() => transport.Uploads.Any(file => !file.FromMinutes && file.Normalization));
            var stopped = Assert.Single(transport.Uploads, file => !file.FromMinutes && file.Normalization);
            configuration[JorfStock.Authorizations + ":0:MayUpload"] = "false";
            transport.CompleteMinutesRaw = true;
            await FollowUntil(() => transport.Deleted.Contains($"/v1/files/input-{stopped.Number}") &&
                transport.Submissions.Any(file => file.FromMinutes && file.Normalization));
            Assert.DoesNotContain(stopped, transport.Submissions);

            configuration[JorfStock.Authorizations + ":0:MayUpload"] = "true";
            await Follow();
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (
                    SELECT FROM knowledge.document_analysis_attempt a
                    JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
                    WHERE b.kind = 'jorf' AND a.contract_version = 'normalized-facts-v1'
                      AND a.status = 'submission_started' AND a.remote_batch_id IS NULL)
                """));
            var jorfFiles = transport.Uploads.Where(file => !file.FromMinutes).ToArray();

            configuration["Sync:Sources:jorf"] = "invalide";
            transport.CompleteMinutesNormalization = true;
            await FollowUntil(() => minutesResumed && transport.Submissions.Where(file => file.FromMinutes).All(file =>
                transport.Deleted.Contains($"/v1/files/input-{file.Number}") &&
                transport.Deleted.Contains($"/v1/files/output-{file.Number}")));
            minutesResumed = false;
            await Follow(NullLogger.Instance);
            Assert.True(minutesResumed);
            Assert.False(published);
            Assert.Equal(jorfFiles, transport.Uploads.Where(file => !file.FromMinutes));
            Assert.Single(transport.Submissions, file => !file.FromMinutes);
            Assert.Equal((2, 0.000018m), await db.QuerySingleAsync<(int, decimal)>("""
                SELECT count(*)::int, sum(a.settled_cost_usd)
                FROM knowledge.document_analysis_attempt a
                JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
                WHERE b.input_document_id = @DocumentId AND a.settled_cost_usd > 0
                """, minutes));

            configuration["Sync:Sources:jorf"] = "true";
            await FollowUntil(() => transport.Submissions.Any(file => !file.FromMinutes && file.Normalization));
            configuration["Sync:Sources:jorf"] = "false";
            await FollowUntil(() => published && transport.Deleted.Count >= 10);
            Assert.Equal((holder, effective, role, signature),
                await db.QuerySingleAsync<(string, string, string, string)>(reading, new { SecondArticle }));
            Assert.Equal(1, transport.UnavailableReads);
            Assert.Equal(4, transport.Submissions.Count);
            var expectedFiles = transport.Uploads.Select(file => $"/v1/files/input-{file.Number}")
                .Concat(transport.Submissions.Select(file => $"/v1/files/output-{file.Number}"))
                .Append($"/v1/files/error-{transport.Submissions.Single(file => !file.FromMinutes && !file.Normalization).Number}");
            Assert.Equal(expectedFiles.Order(StringComparer.Ordinal), transport.Deleted.Order(StringComparer.Ordinal));

            const string facts = """
                SELECT d.source, n.facts -> 0 ->> 'nature', n.facts -> 0 ->> 'titulaire'
                FROM knowledge.document_normalized_facts n
                JOIN ingestion.document d ON d.id = n.document_id
                ORDER BY d.source
                """;
            Assert.Equal([("jorf", "nomination", holder), (minutesSource, "nomination", holder)],
                await db.QueryAsync<(string, string, string)>(facts));
            var paid = await db.QueryAsync<(string Source, string Contract, string Project, string Tariff, decimal Cost)>("""
                SELECT d.source, a.contract_version, a.batch_project_id, a.pricing_version, a.settled_cost_usd
                FROM knowledge.document_analysis_attempt a
                JOIN knowledge.document_analysis_binding b ON b.attempt_id = a.id
                JOIN ingestion.document d ON d.id = b.input_document_id
                WHERE a.settled_cost_usd > 0
                ORDER BY d.source, a.contract_version
                """);
            Assert.Equal(
            [
                ("jorf", "normalized-facts-v1", luna.Destination, luna.BatchPricingVersion, 0.000009m),
                ("jorf", "raw-facts-v1", luna.Destination, luna.BatchPricingVersion, 0.000009m),
                (minutesSource, "normalized-facts-v1", luna.Destination, luna.BatchPricingVersion, 0.000009m),
                (minutesSource, "raw-facts-v1", luna.Destination, luna.BatchPricingVersion, 0.000009m)
            ], paid);

            var calls = transport.Calls;
            var mixed = await stock.ImportSnapshotAsync(snapshot, default, (baseline.BatchId.Value, [FirstArticle, SecondArticle]));
            Assert.Equal(("unchanged", 2L), (mixed.Outcome, mixed.Revision));
            Assert.Equal("unchanged", (await stock.ImportSnapshotAsync(snapshot, default)).Outcome);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.jorf_decision"));

            var readingKey = await db.QuerySingleAsync<string>("""
                SELECT external_id FROM ingestion.document WHERE analysis_input ->> 'ArticleId' = @SecondArticle
                ORDER BY id LIMIT 1
                """, new { SecondArticle });
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", readingKey, default);
            Assert.True(await projection.RebuildAsync("jorf", default));
            configuration["Sync:Sources:jorf"] = "true";
            await Follow();
            Assert.Equal(FirstArticle, await db.QuerySingleAsync<string>("SELECT article_id FROM read_model.jorf_decision"));
            Assert.Equal((minutesSource, "nomination", holder), await db.QuerySingleAsync<(string, string, string)>(facts));
            Assert.Equal(calls, transport.Calls);
            Assert.Equal((0m, 0.000036m), await db.QuerySingleAsync<(decimal, decimal)>("""
                SELECT sum(reserved_usd), sum(settled_usd) FROM knowledge.document_analysis_daily_budget
                """));
        });

    [PostgreSqlFact]
    public Task LeRejeuCibleRecupereLaFonctionAttesteeSansModifierLArticleVoisin() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string role = "chargée de mission";
            const string model = "gpt-6.1-terra";
            var archiveVersion = JorfStock.MappingVersion + ":1990-2026";
            const string decisions = """
                SELECT article_id, external_id, extracted_role_title
                FROM read_model.jorf_decision
                WHERE revision = @Revision
                ORDER BY article_id
                """;
            var projection = new IdentityProjection(dataSource);
            var snapshot = Stock('a');
            var document = snapshot.Document;
            var act = snapshot.Acts.Single();
            var first = act.Facts[0];
            var second = act.Facts[1];
            var path = $"jorf/arti/JORF/ARTI/99/00/00/00/02/{FirstArticle}.xml";
            string Locator(int index) => $"{path} :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment {index} ({FirstArticle})";
            var factKey = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{FirstArticle}\n{first.Kind}\n{first.ContextExcerpt}\n{first.Excerpt}")));
            first = first with
            {
                Id = "jorf:fact:" + factKey,
                Locator = Locator(2),
                ContextLocator = Locator(1),
                ExtractedRoleTitle = null
            };
            snapshot = snapshot with { Acts = [act with { Facts = [first, second] }] };
            var stock = await JorfStock.AcceptAsync(dataSource, snapshot, default);
            Assert.Equal("accepted", stock.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(stock.BatchId!.Value, "jorf", stock.Revision), default);
            var firstDecision = "jorf:decision:" + first.Id;
            var neighbor = (SecondArticle, "jorf:decision:" + second.Id, second.ExtractedRoleTitle);
            Assert.Equal(new[] { (FirstArticle, firstDecision, first.ExtractedRoleTitle), neighbor },
                await db.QueryAsync<(string, string, string?)>(decisions, new { stock.Revision }));

            var requestKey = $"{FirstArticle}:{document.Sha256}:{archiveVersion}";
            var aliases = new[] { document.Filename, TextId, FirstArticle };
            Assert.True(JorfConnector.TryStockEditionOrder(document.Filename, out var editionOrder));
            var capture = JsonSerializer.Serialize(new
            {
                TextId,
                ArticleId = FirstArticle,
                Path = path,
                act.Title,
                Kind = "prime_minister_cabinet",
                Segments = new[] { first.ContextExcerpt, first.Excerpt },
                EditionOrder = editionOrder,
                PublishedOn = act.PublishedAt,
                ArchiveSha256 = document.Sha256,
                ArchiveVersion = archiveVersion,
                Aliases = aliases
            });
            var input = JsonSerializer.Serialize(new[]
            {
                new
                {
                    article = FirstArticle, title = act.Title,
                    segments = new Dictionary<int, string> { [1] = first.ContextExcerpt!, [2] = first.Excerpt }
                }
            });
            var request = JsonSerializer.Serialize(new { model, input });
            var valid = new
            {
                article = FirstArticle,
                kind = first.Kind,
                name = first.PersonName,
                role,
                effective_at = first.EffectiveAt,
                segment = 2,
                scope_segment = 1,
                scope_end_segment = (int?)null
            };
            var output = JsonSerializer.Serialize(new
            {
                facts = new[] { valid with { role = "chargée de projet", segment = 3 },
                    valid with { name = second.PersonName }, valid with { effective_at = "2026-01-01" } }
            });
            var response = JsonSerializer.Serialize(new
            {
                status = "completed",
                output = new[] { new
                {
                    type = "message", role = "assistant", status = "completed",
                    content = new[] { new { type = "output_text", text = output } }
                } }
            });
            var attemptId = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO knowledge.document_analysis_daily_budget (budget_day) VALUES (current_date);
                INSERT INTO knowledge.document_analysis_attempt
                    (id, reuse_key, model, contract_version, prompt_version, schema_version, pricing_version,
                     request_sha256, request_json, origin_kind, origin_request_key, origin_lease_token,
                     budget_day, reserved_cost_usd, status, response_json)
                VALUES (@attemptId, repeat('b', 64), @model, 'jorf-institutional-v1', '3', '1', 'test',
                        encode(sha256(convert_to(@request, 'UTF8')), 'hex'), @request, 'jorf', @requestKey,
                        gen_random_uuid(), current_date, 0.01, 'response_received', @response);
                WITH captured AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                                                    collected_at, sha256, analysis_input)
                    VALUES ('jorf', @requestKey, 'analysis-input:measure-article:1', @Producer, @Title, @url,
                            @License, CAST(@CollectedAt AS timestamptz), encode(sha256(convert_to(@capture, 'UTF8')), 'hex'),
                            CAST(@capture AS jsonb))
                    RETURNING id, sha256
                ), request AS (
                    INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority,
                                                              documentary_generation, documentary_input, outcome)
                    SELECT 'jorf', @requestKey, id, 1, 1, decode(sha256, 'hex'), 'analysis-ready' FROM captured
                )
                INSERT INTO knowledge.document_analysis_binding
                    (attempt_id, kind, request_key, input_revision, documentary_generation,
                     document_sha256, document_version, input_document_id, document_aliases)
                SELECT @attemptId, 'jorf', @requestKey, id, 1, sha256, 'measure-article:1', id, @aliases
                FROM captured
                """, new
            {
                attemptId,
                model,
                requestKey,
                request,
                response,
                capture,
                aliases,
                act.Title,
                document.Producer,
                document.License,
                document.CollectedAt,
                url = $"https://www.legifrance.gouv.fr/jorf/article_jo/{FirstArticle}"
            });

            var selection = (stock.BatchId.Value, new[] { FirstArticle });
            var replay = await JorfStock.AcceptAsync(dataSource, snapshot, default, selection);
            Assert.Equal("accepted", replay.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(replay.BatchId!.Value, "jorf", replay.Revision), default);
            Assert.Equal((FirstArticle, firstDecision, (string?)role),
                await db.QuerySingleAsync<(string, string, string?)>(decisions, new { replay.Revision }));
            Assert.Equal(neighbor, await db.QuerySingleAsync<(string, string, string?)>("""
                SELECT article_id, external_id, extracted_role_title FROM read_model.jorf_decision
                WHERE article_id = @SecondArticle AND revision = @Revision
                """, new { SecondArticle, stock.Revision }));

            var repeated = await JorfStock.AcceptAsync(dataSource, snapshot, default, selection);
            Assert.Equal(("unchanged", replay.BatchId, replay.Revision), (repeated.Outcome, repeated.BatchId, repeated.Revision));
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT n.analysis_binding_id = b.binding_id AND d.document_key = @ExternalId
                FROM ingestion.nominal_decision_observation n
                JOIN knowledge.document_analysis_binding b ON b.attempt_id = @attemptId
                JOIN read_model.jorf_decision d USING (observation_id)
                WHERE n.batch_id = @BatchId
                """, new { attemptId, replay.BatchId, document.ExternalId }));

            var missingFirst = snapshot with { Acts = [act with { Facts = [second] }] };
            var pending = await JorfStock.AcceptAsync(dataSource, missingFirst, default,
                (stock.BatchId.Value, [FirstArticle, SecondArticle]));
            Assert.Equal("accepted", pending.Outcome);

            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET documentary_generation = documentary_generation + 1
                WHERE kind = 'jorf' AND request_key = @requestKey
                """, new { requestKey });
            await projection.ProjectAsync(ObservationBatchAccepted.Create(pending.BatchId!.Value, "jorf", pending.Revision), default);
            Assert.Equal(neighbor, await db.QuerySingleAsync<(string, string, string?)>(decisions, new { pending.Revision }));
            Assert.Equal(role, (await db.QuerySingleAsync<(string, string, string?)>(decisions, new { replay.Revision })).Item3);

            var stale = await JorfStock.AcceptAsync(dataSource, snapshot, default,
                (stock.BatchId.Value, [FirstArticle, SecondArticle]));
            Assert.Equal("accepted", stale.Outcome);
            Assert.Null(await db.QuerySingleAsync<string?>("""
                SELECT extracted_role_title FROM ingestion.nominal_decision_observation
                WHERE batch_id = @BatchId AND article_id = @FirstArticle
                """, new { stale.BatchId, FirstArticle }));

            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", requestKey, default);
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT b.withdrawn_at IS NOT NULL AND d.analysis_input IS NULL
                    AND a.request_json IS NULL AND a.response_json IS NULL
                FROM knowledge.document_analysis_binding b
                JOIN ingestion.document d ON d.id = b.input_document_id
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                WHERE b.attempt_id = @attemptId
                """, new { attemptId }));
            Assert.Empty(await db.QueryAsync<string>("""
                SELECT external_id FROM ingestion.public_observation WHERE batch_id = @BatchId
                """, new { replay.BatchId }));
            Assert.Equal(new[] { (FirstArticle, firstDecision, first.ExtractedRoleTitle), neighbor },
                await db.QueryAsync<(string, string, string?)>(decisions, new { stock.Revision }));
        });

    [PostgreSqlFact]
    public Task UnStockVideOuUneSelectionSurUneAutreEmpreinteNeRemplacePasLeStock() =>
        WithDatabase(async (dataSource, db) =>
        {
            var snapshot = Stock('a');
            var stock = await JorfStock.AcceptAsync(dataSource, snapshot, default);
            Assert.Equal("accepted", stock.Outcome);
            await new IdentityProjection(dataSource).ProjectAsync(ObservationBatchAccepted.Create(stock.BatchId!.Value, "jorf", stock.Revision), default);

            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                Stock('b', day: 9) with { Acts = [], Texts = 0, Articles = 0 }, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                Stock('b'), default, (stock.BatchId.Value, [FirstArticle])));
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                Stock('b') with { Stock = new("stock:2026", new DateOnly(2026, 1, 1), snapshot.Stock!.End) }, default));
            Assert.Equal("unchanged", (await JorfStock.AcceptAsync(dataSource, snapshot, default)).Outcome);
            Assert.Single(await db.QueryAsync<string>("SELECT source FROM events.event_journal WHERE source = 'jorf'"));
        });

    [PostgreSqlFact]
    public Task UneReeditionCibleeConserveLaCitationAttesteeEtEcarteLaPreuveAnterieure() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string decisions = "SELECT article_id FROM read_model.jorf_decision ORDER BY article_id";
            var projection = new IdentityProjection(dataSource);
            var stock = Stock('a');
            var act = stock.Acts.Single();
            var scope = FirstScope(act);
            await AcceptAndProjectAsync(dataSource, projection, stock);
            await AcceptAndProjectAsync(dataSource, projection, Daily('b', 9) with { ReplacedArticles = [scope] });
            Assert.Equal(new[] { FirstArticle, SecondArticle }, await db.QueryAsync<string>(decisions));

            var corrected = scope with { Segments = ["Article modifié sans mesure nominative."] };
            await AcceptAndProjectAsync(dataSource, projection, Daily('c', 11) with { ReplacedArticles = [corrected] });
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));

            await AcceptAndProjectAsync(dataSource, projection, Appointment(act, 'd', 10));
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task LeRejeuRespecteLesSegmentsConsecutifsDuContexteMemeQuandUnIntituleSeRepete() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string decisions = "SELECT article_id FROM read_model.jorf_decision ORDER BY article_id";
            const string service = "Au service technique";
            var projection = new IdentityProjection(dataSource);
            var stock = Stock('a');
            var act = stock.Acts.Single();
            var fact = act.Facts[0];
            var heading = fact.ContextExcerpt!;
            var cited = fact with
            {
                ContextLocator = "article 1, segments 3 à 4",
                ContextExcerpt = service + "\n" + heading,
                Locator = "article 1, segment 5"
            };
            var scope = FirstScope(act) with { Segments = [service, "Alinéa précédent.", service, heading, fact.Excerpt] };
            await AcceptAndProjectAsync(dataSource, projection, stock with { Acts = [act with { Facts = [cited, act.Facts[1]] }] });
            await AcceptAndProjectAsync(dataSource, projection, Daily('b', 9) with { ReplacedArticles = [scope] });
            Assert.Equal(new[] { FirstArticle, SecondArticle }, await db.QueryAsync<string>(decisions));

            // Earlier readers discarded order and repetition. Only a missing line disproves the passage.
            Assert.Equal((true, false), await db.QuerySingleAsync<(bool, bool)>("""
                SELECT ingestion.cites_passage(ARRAY[citations[4], citations[1]], false, @Title, @ContextExcerpt),
                       ingestion.cites_passage(ARRAY[citations[4]], false, @Title, @ContextExcerpt)
                FROM ingestion.nominal_article_scope
                """, new { act.Title, cited.ContextExcerpt }));

            var amended = scope with { Segments = [service, "Alinéa précédent.", heading, service, fact.Excerpt] };
            await AcceptAndProjectAsync(dataSource, projection, Daily('c', 11) with { ReplacedArticles = [amended] });
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));

            await AcceptAndProjectAsync(dataSource, projection, Daily('d', 10) with
            {
                Acts = [act with { Facts = [cited] }],
                ReplacedArticles = [scope]
            });
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task UnStockBorneA2025NePrimePasSurLaQuotidienneCorrigeantUnArticleDe2026() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string historicalText = "JORFTEXT990000000004";
            const string historicalArticle = "JORFARTI990000000005";
            const string decisions = "SELECT article_id FROM read_model.jorf_decision ORDER BY article_id";
            var projection = new IdentityProjection(dataSource);
            var stock = Stock('a');
            var act = stock.Acts.Single();
            var historical = Stock('b', day: 12);
            await AcceptAndProjectAsync(dataSource, projection, stock);
            historical = historical with
            {
                ArchiveKey = $"jorf:{historical.Document.Sha256}:year:2025",
                Stock = new("stock:2025", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31)),
                Acts = [act with
                {
                    Id = "jorf:act:" + historicalText,
                    JorfText = historicalText,
                    Nor = "TESX2500001D",
                    Url = "https://www.legifrance.gouv.fr/jorf/id/" + historicalText,
                    PublishedAt = "2025-11-02",
                    SignedAt = "2025-10-28",
                    Facts = [act.Facts[1] with { Id = "jorf:fact:" + new string('3', 64), ArticleId = historicalArticle }]
                }],
                Articles = 1
            };
            await AcceptAndProjectAsync(dataSource, projection, historical);
            Assert.Equal(new[] { FirstArticle, SecondArticle, historicalArticle }, await db.QueryAsync<string>(decisions));

            await AcceptAndProjectAsync(dataSource, projection, Daily('c', 10) with
            {
                Acts = historical.Acts,
                ReplacedArticles =
                [
                    FirstScope(act) with { Segments = ["Article modifié sans mesure nominative."] },
                    new(historicalText, historicalArticle, new DateOnly(2025, 11, 2))
                ]
            });
            Assert.Equal(new[] { SecondArticle, historicalArticle }, await db.QueryAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task LeRetraitParCleNueDuneQuotidienneResisteALaCollecteEtALaReconstruction() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string decisions = "SELECT article_id FROM read_model.jorf_decision ORDER BY article_id";
            var projection = new IdentityProjection(dataSource);
            var store = new SnapshotStore(dataSource);
            var stock = Stock('a');
            var act = stock.Acts.Single();

            await AcceptAndProjectAsync(dataSource, projection, stock with
            {
                Acts = [act with { Facts = [act.Facts[1]] }],
                Articles = 1
            });
            var withdrawnBeforeAcceptance = Appointment(act, 'b', 9);
            await store.WithdrawAsync("jorf", "document", withdrawnBeforeAcceptance.ArchiveKey, default);
            Assert.Equal("withdrawn", (await JorfStock.AcceptAsync(dataSource, withdrawnBeforeAcceptance, default)).Outcome);
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));

            var withdrawnAfterAcceptance = Appointment(act, 'c', 10);
            await AcceptAndProjectAsync(dataSource, projection, withdrawnAfterAcceptance);
            Assert.Equal(new[] { FirstArticle, SecondArticle }, await db.QueryAsync<string>(decisions));
            await store.WithdrawAsync("jorf", "document", withdrawnAfterAcceptance.ArchiveKey, default);
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));
            Assert.Equal("withdrawn", (await JorfStock.AcceptAsync(dataSource, withdrawnAfterAcceptance, default)).Outcome);
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task LeManifestePrimeSurLaPreuveDuJourEtLeRetraitPermanentSurLaSuivante() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string decisions = "SELECT DISTINCT article_id FROM read_model.jorf_decision";
            const string journal = "SELECT count(*) FROM events.event_journal WHERE source = 'jorf'";
            var projection = new IdentityProjection(dataSource);
            var stock = Stock('e');
            var act = stock.Acts.Single();

            var initial = Appointment(act, 'a', 9);
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource, initial, default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(journal));
            await AcceptAndProjectAsync(dataSource, projection, stock with { Acts = initial.Acts });
            await AcceptAndProjectAsync(dataSource, projection, initial);
            Assert.Equal(FirstArticle, await db.QuerySingleAsync<string>(decisions));
            Assert.Equal("unchanged", (await JorfStock.AcceptAsync(dataSource, initial, default)).Outcome);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                JorfStock.AcceptAsync(dataSource, Appointment(act, 'f', 9), default));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(journal));

            await AcceptAndProjectAsync(dataSource, projection, Appointment(act, 'b', 10) with
            {
                RemovedNominalObjects = [new(JorfNominalObjectKind.Article, FirstArticle)]
            });
            Assert.Empty(await db.QueryAsync<string>(decisions));

            await AcceptAndProjectAsync(dataSource, projection, Appointment(act, 'c', 11));
            Assert.Equal(FirstArticle, await db.QuerySingleAsync<string>(decisions));
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", FirstArticle, default);
            Assert.Empty(await db.QueryAsync<string>(decisions));

            await AcceptAndProjectAsync(dataSource, projection, Appointment(act, 'd', 12));
            Assert.Empty(await db.QueryAsync<string>(decisions));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Empty(await db.QueryAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task LeJournalHistoriqueConserveLesRetraitsEtLesArchivesDeStructureDejaProjetes() =>
        WithDatabase(async (dataSource, db) =>
        {
            await JorfStock.AcceptAsync(dataSource, Stock('a'), default);
            var removal = Daily('b', 9) with { RemovedNominalObjects = [new(JorfNominalObjectKind.Article, FirstArticle)] };
            await JorfStock.AcceptAsync(dataSource, removal, default);
            await JorfStock.AcceptAsync(dataSource, Daily('c', 10) with
            {
                ReplacedTexts = [new(TextId, new DateOnly(2026, 11, 2))]
            }, default);
            var withdrawn = Daily('d', 11) with { RemovedNominalObjects = removal.RemovedNominalObjects };
            await JorfStock.AcceptAsync(dataSource, withdrawn, default);

            // V counted received facts before deduplication and could accept
            // removals before analysis, or a complete archive of structure only.
            await db.ExecuteAsync("""
                DELETE FROM events.outbox;
                DELETE FROM events.event_journal;
                DELETE FROM ingestion.source_scope WHERE source = 'jorf';
                ALTER TABLE ingestion.batch ADD COLUMN IF NOT EXISTS nominal_text_scope_complete boolean DEFAULT false;
                UPDATE ingestion.batch SET publication_scope = '', native_publication = false,
                    publication_mode = CASE WHEN revision = 1 THEN 'snapshot' ELSE 'incremental' END,
                    received = CASE WHEN revision = 1 THEN received + 1 ELSE 0 END,
                    nominal_text_scope_complete = revision = 3 WHERE source = 'jorf';
                UPDATE ingestion.document d SET version = 'rules:27:daily-removals' FROM ingestion.batch b
                WHERE d.id = b.document_id AND b.source = 'jorf' AND b.revision IN (2, 4);
                DELETE FROM ingestion.nominal_text_scope;
                DELETE FROM ingestion.batch_coverage WHERE kind = 'changed_document';
                INSERT INTO knowledge.source_projection (source, revision) VALUES ('jorf', 4)
                """);
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", withdrawn.ArchiveKey, default);

            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton(dataSource).AddSingleton<JournalRecovery>().AddSingleton(JorfStock.Journal).BuildServiceProvider();
            Assert.Equal(3, await services.GetRequiredService<JournalRecovery>().RecoverAsync("jorf", default));
            Assert.Equal(new long[] { 1, 2, 3 }, await db.QueryAsync<long>(
                "SELECT revision FROM events.event_journal WHERE source = 'jorf' ORDER BY revision"));
            Assert.Equal(0, await services.GetRequiredService<JournalRecovery>().RecoverAsync("jorf", default));
        });

    [PostgreSqlFact]
    public Task LaRepriseDuJournalConserveLesRetraitsEtLesEditionsSansDecision() =>
        WithDatabase(async (dataSource, db) =>
        {
            var stock = Stock('a');
            var initial = await JorfStock.AcceptAsync(dataSource, stock, default);
            var daily = await JorfStock.AcceptAsync(dataSource, Appointment(stock.Acts.Single(), 'b', 9), default);
            var removal = await JorfStock.AcceptAsync(dataSource, Daily('c', 10) with
            {
                RemovedNominalObjects = [new(JorfNominalObjectKind.Article, FirstArticle)]
            }, default);
            var withdrawn = Appointment(stock.Acts.Single(), 'd', 11);
            await JorfStock.AcceptAsync(dataSource, withdrawn, default);
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", withdrawn.ArchiveKey, default);
            var incomplete = await JorfStock.AcceptAsync(dataSource, Daily('e', 12) with
            {
                ReplacedTexts = [new(TextId, new DateOnly(2026, 11, 2))]
            }, default);
            await db.ExecuteAsync("""
                DELETE FROM events.outbox USING events.event_journal j
                WHERE outbox.event_id = j.event_id AND j.source = 'jorf';
                DELETE FROM events.event_journal WHERE source = 'jorf';
                DELETE FROM ingestion.batch_coverage WHERE batch_id = @BatchId
                """, new { incomplete.BatchId });

            using var provider = new StockCatalogue();
            var reader = new JorfStock(dataSource, new JorfConnector(provider, TimeProvider.System), new JorfCatalogueReader(provider));
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton(dataSource).AddSingleton<JournalRecovery>().AddSingleton(JorfStock.Journal).AddSingleton(reader).BuildServiceProvider();
            Assert.Equal("unchanged", (await CanonicalHost.ImportAsync(services, "jorf", default, archive: "auto"))?.Outcome);
            Assert.Equal(new[] { initial.BatchId, daily.BatchId, removal.BatchId }, await db.QueryAsync<Guid?>("""
                SELECT import_id FROM events.event_journal JOIN events.outbox USING (event_id)
                WHERE source = 'jorf' AND status = 'pending' ORDER BY revision
                """));

            var projection = new IdentityProjection(dataSource);
            foreach (var batch in new[] { removal, daily, initial })
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch.BatchId!.Value, "jorf", batch.Revision), default);
            Assert.Equal("unchanged", (await CanonicalHost.ImportAsync(services, "jorf", default, archive: "auto"))?.Outcome);
            Assert.Equal(SecondArticle, await db.QuerySingleAsync<string>("SELECT article_id FROM read_model.jorf_decision"));
            Assert.Equal((5, 3, 3), await db.QuerySingleAsync<(int, int, int)>("""
                SELECT count(*), count(j.event_id), count(c.event_id)
                FROM ingestion.batch b LEFT JOIN events.event_journal j ON j.import_id = b.id
                LEFT JOIN events.consumer_receipts c ON c.event_id = j.event_id WHERE b.source = 'jorf'
                """));
        });

    [PostgreSqlFact]
    public Task LeRattrapageConserveLesAnnoncesDisparuesEtPoursuitLesAutresEditions() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string missing = "JORF_20261208-114907.tar.gz";
            const string invalid = "JORF_20261209-114907.tar.gz";
            const string structure = "JORF_20261210-114907.tar.gz";
            const string next = "JORF_20261211-114907.tar.gz";
            using var provider = new StockCatalogue();
            provider.Daily[missing] = null;
            provider.Daily[invalid] = [1, 2, 3];
            provider.Daily[structure] = JorfRemovalManifestTests.StructureArchive();
            provider.Daily[next] = null;
            JorfStock Reader() => new(dataSource, new JorfConnector(provider, TimeProvider.System), new JorfCatalogueReader(provider));

            await JorfStock.AcceptAsync(dataSource, Stock('a'), default);
            Assert.Equal("catch-up", (await Reader().ImportAsync("auto", default)).Outcome);
            Assert.Equal(new[] { missing, invalid, structure }, provider.Requests);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal WHERE source = 'jorf'"));

            provider.Daily.Remove(missing);
            provider.Requests.Clear();
            var resumed = await Reader().CollectAsync(new ConfigurationBuilder().Build(), DateTimeOffset.UtcNow, default);
            Assert.Equal("invalid-edition", resumed.Outcome);
            Assert.Equal(next, provider.Requests.First());
            Assert.DoesNotContain(structure, provider.Requests);

            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            const string path = "/api/jorf/coverage";
            var coverage = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(new[] { (missing, "archive-unavailable"), (invalid, "invalid-edition"), (next, "archive-unavailable") },
                coverage.GetProperty("dailyIssues").EnumerateArray().Select(row =>
                    (row.GetProperty("filename").GetString()!, row.GetProperty("outcome").GetString()!)));

            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", missing, default);
            coverage = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(new[] { invalid, next }, coverage.GetProperty("dailyIssues").EnumerateArray()
                .Select(row => row.GetProperty("filename").GetString()));
        });

    [PostgreSqlFact]
    public Task UnStockIntegralIndisponibleNeBloquePasLesQuotidiennesSurLeStockRecent() =>
        WithDatabase(async (dataSource, db) =>
        {
            var end = new DateOnly(2026, 11, 8);
            var recent = Stock('a') with { Stock = new("stock", end.AddDays(-JorfConnector.RecentPublicationDays), end) };
            await JorfStock.AcceptAsync(dataSource, recent, default);
            const string cut = "JORF_20261208-114907.tar.gz";
            using var provider = new StockCatalogue { Interrupted = cut };
            provider.Daily[cut] = null;
            provider.Daily["JORF_20261209-114907.tar.gz"] = null;
            provider.Daily["JORF_20261210-114907.tar.gz"] = JorfRemovalManifestTests.StructureArchive();
            provider.Daily["JORF_20261211-114907.tar.gz"] = null;
            var reader = new JorfStock(dataSource, new JorfConnector(provider, TimeProvider.System), new JorfCatalogueReader(provider));

            var partial = await reader.ImportAsync("auto", default);
            Assert.Equal("partial", partial.Outcome);
            Assert.Equal(2, partial.Revision);
            Assert.Equal("archive-unavailable", await db.QuerySingleAsync<string>(
                "SELECT outcome FROM ingestion.collection_jorf_daily_issue WHERE archive = @cut", new { cut }));
            Assert.Equal(partial.Revision, (await reader.ImportAsync("auto", default)).Revision);
            Assert.Null(await db.ExecuteScalarAsync<DateTime?>(
                "SELECT last_confirmed_at FROM ingestion.batch WHERE source = 'jorf' AND revision = 1"));
        });

    [PostgreSqlFact]
    public Task LeStockEnEchecEtLesPremieresTentativesQuotidiennesOntDesEcheancesDistinctes() =>
        WithDatabase(async (dataSource, db) =>
        {
            var end = new DateOnly(2026, 11, 8);
            var recent = Stock('a') with { Stock = new("stock", end.AddDays(-JorfConnector.RecentPublicationDays), end) };
            await JorfStock.AcceptAsync(dataSource, recent, default);
            using var provider = new StockCatalogue();
            var archives = Enumerable.Range(10, 6).Select(day => $"JORF_202612{day}-114907.tar.gz").ToArray();
            foreach (var name in archives)
                provider.Daily[name] = JorfRemovalManifestTests.StructureArchive(name[5..20]);
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", archives[3], default);

            var clock = new CollectionClock { Now = new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero) };
            var config = new ConfigurationBuilder().Build();
            var schedules = CanonicalWorker.EnabledSchedules(config);
            var schedule = Assert.Single(schedules, item => item.Source == JorfConnector.Source);
            JorfStock Reader() => new(dataSource, new JorfConnector(provider, clock), new JorfCatalogueReader(provider));
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton(dataSource).AddSingleton<JournalRecovery>().AddSingleton(Reader()).BuildServiceProvider();
            using var worker = new CanonicalWorker.SnapshotCollection(schedules, services, dataSource, clock,
                NullLogger<CanonicalWorker.SnapshotCollection>.Instance);

            var delay = await worker.RunOnceAsync(schedule, default);
            Assert.Equal(TimeSpan.FromSeconds(15), delay);
            Assert.Equal(new[] { Filename, archives[0], archives[1], archives[2] }, provider.Requests);

            clock.Now += delay;
            var resumed = await Reader().CollectAsync(config, clock.Now, default);
            Assert.Equal("partial", resumed.Outcome);
            Assert.Equal(TimeSpan.FromDays(1) - delay, resumed.Delay);
            Assert.Equal(new[] { Filename, archives[0], archives[1], archives[2], archives[4], archives[5] }, provider.Requests);

            clock.Now += resumed.Delay;
            Assert.Equal(TimeSpan.FromDays(1), await worker.RunOnceAsync(schedule, default));
            Assert.Equal(2, provider.Requests.Count(name => name == Filename));
            Assert.Equal(7, provider.Requests.Count);
            Assert.Equal(6, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal WHERE source = 'jorf'"));
        });

    [PostgreSqlFact]
    public Task LeControleDuStockCompletRespecteSonEcheanceApresRedemarrage() =>
        WithDatabase(async (dataSource, db) =>
        {
            var accepted = await JorfStock.AcceptAsync(dataSource, Stock('a'), default);
            Assert.Equal("accepted", accepted.Outcome);
            DateTimeOffset acceptedAt = await db.QuerySingleAsync<DateTime>(
                "SELECT accepted_at FROM ingestion.batch WHERE id = @BatchId", new { accepted.BatchId });
            const string confirmation = "SELECT last_confirmed_at FROM ingestion.batch WHERE id = @BatchId";
            using var provider = new StockCatalogue();
            var clock = new CollectionClock();
            var registrations = new ServiceCollection().AddLogging()
                .AddSingleton(dataSource).AddSingleton<JournalRecovery>()
                .AddSingleton<TimeProvider>(clock);
            CanonicalHost.RegisterImports(registrations, [JorfConnector.Source]);
            registrations.AddSingleton<IHttpClientFactory>(provider);
            await using var services = registrations.BuildServiceProvider();
            var disabled = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:Sources:jorf"] = "false",
                ["Sync:Sources:jorf-history"] = "false"
            }).Build();
            var historyOnly = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:Sources:jorf"] = "false",
                ["Sync:Sources:jorf-history"] = "true"
            }).Build();
            var automatic = new ConfigurationBuilder().Build();
            var recentOnly = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:Sources:jorf-history"] = "false"
            }).Build();
            Assert.True(JorfStock.IsEnabled(historyOnly));
            Assert.True(JorfStock.IsEnabled(automatic));
            Assert.DoesNotContain(CanonicalWorker.EnabledSchedules(disabled), schedule => schedule.Source == JorfConnector.Source);

            var weeklyCheck = acceptedAt.AddDays(7);
            await CollectAfterRestartAsync(historyOnly, weeklyCheck.AddMinutes(-1));
            Assert.Equal(0, provider.Checks);

            await CollectAfterRestartAsync(historyOnly, weeklyCheck);
            Assert.Equal(1, provider.Checks);
            Assert.Equal(weeklyCheck.UtcDateTime,
                await db.QuerySingleAsync<DateTime>(confirmation, new { accepted.BatchId }));
            var dailyCheck = weeklyCheck.AddDays(1);
            Assert.Equal(TimeSpan.FromMinutes(1), await CollectAfterRestartAsync(automatic, dailyCheck.AddMinutes(-1)));
            await CollectAfterRestartAsync(historyOnly, dailyCheck);
            Assert.Equal(1, provider.Checks);
            await CollectAfterRestartAsync(automatic, dailyCheck);
            Assert.Equal(2, provider.Checks);
            Assert.Equal(dailyCheck.UtcDateTime,
                await db.QuerySingleAsync<DateTime>(confirmation, new { accepted.BatchId }));
            await CollectAfterRestartAsync(recentOnly, dailyCheck.AddHours(1));
            Assert.Equal(2, provider.Checks);
            await CollectAfterRestartAsync(recentOnly, dailyCheck.AddDays(1));
            Assert.Equal(3, provider.Checks);
            Assert.Single(await db.QueryAsync<string>("SELECT source FROM events.event_journal WHERE source = 'jorf'"));

            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", Filename, default);
            await CollectAfterRestartAsync(historyOnly, dailyCheck.AddDays(8));
            Assert.Equal(3, provider.Checks);

            async Task<TimeSpan> CollectAfterRestartAsync(IConfiguration configuration, DateTimeOffset now)
            {
                clock.Now = now;
                var schedules = CanonicalWorker.EnabledSchedules(configuration);
                var schedule = Assert.Single(schedules, item => item.Source == JorfConnector.Source);
                using var worker = new CanonicalWorker.SnapshotCollection(schedules, services, dataSource, clock,
                    NullLogger<CanonicalWorker.SnapshotCollection>.Instance);
                return await worker.RunOnceAsync(schedule, default);
            }
        });

    [PostgreSqlFact]
    public Task UneTacheFictiveConserveSonEcheanceEtRecoitLAnnulation() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = "bulletin-fictif";
            const string version = "edition-v1";
            const string lastAcquisition = "SELECT max(accepted_at) FROM ingestion.batch WHERE source = @source";
            var cadence = TimeSpan.FromMinutes(37);
            var clock = new CollectionClock { Now = DateTimeOffset.UtcNow };
            using var cancellation = new CancellationTokenSource();
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton(dataSource).AddSingleton<JournalRecovery>()
                .AddSingleton(new SnapshotStore(dataSource))
                .BuildServiceProvider();
            var acquisitions = 0;
            var schedule = new CanonicalWorker.CollectionSchedule(source, version, TimeSpan.FromDays(1),
                Collect: async (provider, now, token) =>
                {
                    Assert.Equal(cancellation.Token, token);
                    token.ThrowIfCancellationRequested();
                    var last = await db.QuerySingleAsync<DateTime?>(new CommandDefinition(lastAcquisition,
                        new { source }, cancellationToken: token));
                    if (last is { } acquired && acquired + cadence > now.UtcDateTime)
                        return (acquired + cadence - now.UtcDateTime, null);

                    acquisitions++;
                    var store = provider.GetRequiredService<SnapshotStore>();
                    foreach (var scope in new[] { "recueil", "index" })
                    {
                        var document = new ObservationDocument(scope, version, "Atelier fictif", scope,
                            $"https://bulletin.example/{scope}", "Licence ouverte", now, null, new string('a', 64));
                        var office = new OrganizationObservation(new(scope, "page 1", "official_record", null, []),
                            scope, "Service fictif", "administrative_service", "public", null, [], []);
                        var snapshot = new ObservationSnapshot(source, document, [office], 1, 0,
                            new Dictionary<string, int> { ["organization"] = 1 })
                        { Overlapping = true };
                        Assert.Equal("accepted", (await store.AcceptAsync(snapshot, token, scope: scope)).Outcome);
                    }
                    return (cadence, "accepted");
                });

            Assert.Equal(cadence, await CollectAfterRestartAsync());
            Assert.Equal(new[] { "index", "recueil" }, await db.QueryAsync<string>(
                "SELECT scope FROM ingestion.source_scope WHERE source = @source ORDER BY scope", new { source }));
            clock.Now = (await db.QuerySingleAsync<DateTime>(lastAcquisition, new { source })).AddMinutes(7);
            Assert.Equal(TimeSpan.FromMinutes(30), await CollectAfterRestartAsync());
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(CollectAfterRestartAsync);
            Assert.Equal(1, acquisitions);

            async Task<TimeSpan> CollectAfterRestartAsync()
            {
                using var worker = new CanonicalWorker.SnapshotCollection([schedule], services, dataSource, clock,
                    NullLogger<CanonicalWorker.SnapshotCollection>.Instance);
                return await worker.RunOnceAsync(schedule, cancellation.Token);
            }
        });

    [PostgreSqlFact]
    public Task LeRetraitDuPremierStockConserveLeSujetEtLaPreuveDuSecond() =>
        WithDatabase(async (dataSource, db) =>
        {
            var projection = new IdentityProjection(dataSource);
            var store = new SnapshotStore(dataSource);
            var original = Stock('a');
            var next = Stock('b', day: 9);
            var act = next.Acts.Single();
            var newerFact = act.Facts[0] with
            {
                EffectiveAt = null,
                ExtractedRoleTitle = null,
                Locator = "article 1, segment 3"
            };
            next = next with { Acts = [act with { Nor = null, SignedAt = null, Facts = [newerFact, act.Facts[1]] }] };
            foreach (var stock in new[] { original, next })
            {
                var result = await JorfStock.AcceptAsync(dataSource, stock, default);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision), default);
            }

            const string subjects = """
                SELECT count(*) FROM read_model.jorf_decision decision
                JOIN read_model.identity subject ON subject.entity_id = decision.subject_id
                """;
            Assert.Equal(4, await db.ExecuteScalarAsync<int>(subjects));
            var personKey = "jorf:person:" + newerFact.Id;
            var subject = await db.QuerySingleAsync<Guid>("""
                SELECT entity_id FROM read_model.published_identity
                WHERE source = 'jorf' AND source_entity_id = @personKey
                """, new { personKey });
            await using var app = await StartApiAsync(dataSource);
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var profileUrl = $"/api/persons/{personKey}";
            var entityDecisionsUrl = $"/api/canonical/entities/{subject}/decisions";
            await CheckDecisionsAsync(withSupplement: true);

            await store.WithdrawAsync("jorf", "document", original.ArchiveKey!, default);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(subjects));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT min(revision) FROM read_model.jorf_decision"));
            await CheckDecisionsAsync(withSupplement: false);

            using var invalidCursor = await client.GetAsync(entityDecisionsUrl + "?after=-1");
            Assert.Equal(HttpStatusCode.BadRequest, invalidCursor.StatusCode);

            await store.WithdrawAsync("jorf", "document", $"jorf:{next.Document.Sha256}:year:2026:rules:8", default);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(subjects));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.jorf_decision"));
            Assert.Empty(await db.QueryAsync<string>("SELECT filename FROM read_model.jorf_coverage"));
            using var missingPerson = await client.GetAsync(profileUrl + "/decisions");
            using var missingEntity = await client.GetAsync(entityDecisionsUrl);
            Assert.Equal(HttpStatusCode.NotFound, missingPerson.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missingEntity.StatusCode);

            async Task CheckDecisionsAsync(bool withSupplement)
            {
                var decisions = await client.GetFromJsonAsync<JsonElement>(profileUrl + "/decisions");
                var profile = await client.GetFromJsonAsync<JsonElement>(profileUrl);
                Assert.True(JsonElement.DeepEquals(decisions, profile.GetProperty("decisions")));
                var profileDecision = Assert.Single(decisions.EnumerateArray());
                var page = await client.GetFromJsonAsync<JsonElement>(entityDecisionsUrl + "?limit=1");
                var entityDecision = Assert.Single(page.GetProperty("items").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, page.GetProperty("next").ValueKind);

                var decisionKey = "jorf:decision:" + newerFact.Id;
                Assert.Equal(decisionKey, profileDecision.GetProperty("id").GetString());
                Assert.Equal(decisionKey, entityDecision.GetProperty("observationKey").GetString());
                foreach (var (decision, signed, effective) in new[]
                {
                    (profileDecision, "signedAt", "effectiveAt"), (entityDecision, "signedOn", "effectiveOn")
                })
                {
                    Assert.Equal(withSupplement ? "TESX2600001D" : null, decision.GetProperty("nor").GetString());
                    Assert.Equal(withSupplement ? "2026-10-28" : null, decision.GetProperty(signed).GetString());
                    Assert.Equal(withSupplement ? "2026-11-04" : null, decision.GetProperty(effective).GetString());
                    Assert.False(decision.TryGetProperty("head", out _));
                    Assert.False(decision.TryGetProperty("proofOrder", out _));
                }

                Assert.Equal(withSupplement ? "chargée de mission" : null, profileDecision.GetProperty("extractedRoleTitle").GetString());
                Assert.Equal(withSupplement, entityDecision.TryGetProperty("extractedRoleTitle", out var roleTitle));
                if (withSupplement)
                    Assert.Equal("chargée de mission", roleTitle.GetString());

                var proofs = profileDecision.GetProperty("sources").EnumerateArray().ToArray();
                Assert.Equal(withSupplement ? 2 : 1, proofs.Length);
                Assert.Equal(next.Document.ExternalId, proofs[0].GetProperty("externalId").GetString());
                Assert.Equal(newerFact.Locator, proofs[0].GetProperty("locator").GetString());
                Assert.Equal(entityDecision.GetProperty("sourceReference").GetString(), proofs[0].GetProperty("id").GetString());
                Assert.Equal(withSupplement, entityDecision.TryGetProperty("supplements", out var supplements));
                if (withSupplement)
                {
                    var supplement = Assert.Single(supplements.EnumerateArray());
                    Assert.Equal(original.Document.ExternalId, proofs[1].GetProperty("externalId").GetString());
                    Assert.Equal(supplement.GetProperty("sourceReference").GetString(), proofs[1].GetProperty("id").GetString());
                    Assert.NotEqual(proofs[0].GetProperty("id").GetString(), proofs[1].GetProperty("id").GetString());
                    Assert.False(supplement.TryGetProperty("head", out _));
                    Assert.False(supplement.TryGetProperty("proofOrder", out _));
                }

                var after = entityDecision.GetProperty("evidenceId").GetInt64();
                var exhausted = await client.GetFromJsonAsync<JsonElement>($"{entityDecisionsUrl}?after={after}");
                Assert.Empty(exhausted.GetProperty("items").EnumerateArray());
                Assert.Equal(JsonValueKind.Null, exhausted.GetProperty("next").ValueKind);
            }
        });

    [PostgreSqlFact]
    public Task LesEditionsChevauchantesDUnAutreProducteurConserventLeursPreuves() =>
        CheckCorrectionAsync(annualFirst: true);

    [PostgreSqlFact]
    public Task LaLivraisonTardiveDuRecueilReindexeLesFonctionsAvecLeSirenAtteste() =>
        CheckCorrectionAsync(annualFirst: false);

    private static Task CheckCorrectionAsync(bool annualFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string source = "bulletin-territorial-fictif";
            const string siren = "siren:123456782";
            const string personKey = "btf:personne:7";
            const string decisionKey = "btf:nomination:42";
            const string textId = "btf:texte:42";
            const string articleId = "btf:article:42-1";
            const string organizationKey = "btf:service:5";
            const string roleKey = "btf:fonction:42";
            const string roleTitle = "chargée de mission";
            var signed = new DateOnly(2026, 9, 28);
            var published = new DateOnly(2026, 10, 2);
            var effective = new DateOnly(2026, 10, 4);
            var annual = Edition("btf:recueil:2026", "recueil-v3", 'a', "p. 31");
            var quarterly = Edition("btf:trimestre:2026-4", "trimestre-v2", 'b', "p. 7");
            var stale = Edition("btf:annexe:2026", "annexe-v1", 'c', "p. 12");
            var correction = new ObservationSnapshot(source, Document("btf:rectificatif:42", "rectificatif-v1", 'd'),
                [], 2, 0, new Dictionary<string, int>())
            {
                Overlapping = true,
                ChangedDocuments = new HashSet<string> { annual.Document.ExternalId, stale.Document.ExternalId }
            };
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);

            ObservationDocument Document(string key, string version, char fingerprint) =>
                new(key, version, "Bulletin territorial fictif", "Recueil des décisions",
                    $"https://bulletin.example/{key}", "Licence ouverte Etalab 2.0",
                    new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), published, new string(fingerprint, 64));

            ObservationSnapshot Edition(string key, string version, char fingerprint, string locator) => new(source,
                Document(key, version, fingerprint),
                [
                    new PersonObservation(new(personKey, locator, "official_record", published, [key],
                            SourceRecordId: key + ":titulaire"),
                        personKey, "Camille", "Casfictif"),
                    new NominalDecisionObservation(new(decisionKey, locator, "official_record", published, [key],
                            SourceRecordId: articleId),
                        personKey, "nomination", textId, articleId, "Décision de nomination",
                        "Camille Casfictif est nommée chargée de mission.", published, signed, effective,
                        ExtractedRoleTitle: roleTitle),
                    new OrganizationObservation(new(organizationKey, locator, "official_record", published, [key]),
                        organizationKey, "Service territorial fictif", "legal_unit", "public", null, [], [siren],
                        SirenEvidence: SirenEvidence.Attestation),
                    new PositionObservation(new(roleKey, locator, "official_record", published, [key]),
                        personKey, organizationKey, roleTitle, "administrative_assignment", "observed_current",
                        EffectiveFrom: effective, EffectiveFromPrecision: "day")
                ],
                4, 0, new Dictionary<string, int> { ["nominal_decision"] = 1, ["position"] = 1 })
            { Overlapping = true };

            var annualDelivery = await AcceptEditionAsync(annual, "recueil:2026");
            var quarterlyDelivery = await AcceptEditionAsync(quarterly, "trimestre:2026-4");
            await projection.ProjectAsync(annualFirst ? annualDelivery : quarterlyDelivery, default);
            await projection.ProjectAsync(annualFirst ? quarterlyDelivery : annualDelivery, default);
            var staleDelivery = await AcceptEditionAsync(stale, "annexe:2026");

            Assert.Equal("unchanged", (await store.AcceptAsync(annual, default, scope: "recueil:2026")).Outcome);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(quarterly, default, scope: "recueil:2026"));
            var subject = await db.QuerySingleAsync<Guid>("""
                SELECT entity_id FROM read_model.published_identity
                WHERE source = @source AND source_entity_id = @personKey
                """, new { source, personKey });
            var first = (annual.Document.ExternalId, "recueil-v3", "recueil:2026", "p. 31");
            var second = (quarterly.Document.ExternalId, "trimestre-v2", "trimestre:2026-4", "p. 7");
            await CheckAsync([first, second]);
            Assert.Equal([siren, siren], await db.QueryAsync<string>("""
                SELECT c.block_value::jsonb ->> 1 FROM knowledge.reconciliation_candidate_evidence c
                JOIN read_model.projected_position p USING (observation_id)
                WHERE p.person_id = @subject AND c.block_kind = 'holder-organization'
                """, new { subject }));

            SnapshotResult corrected;
            await using (var transaction = await db.BeginTransactionAsync())
            {
                corrected = await SnapshotStore.AcceptAsync(db, transaction, correction, "rectificatif:42", null, default);
                Assert.Equal("accepted", corrected.Outcome);

                // Le producteur fictif désigne les preuves corrigées et leurs participants dans ces deux lots.
                var invalid = (await db.QueryAsync<long>("""
                    SELECT id FROM ingestion.observation
                    WHERE batch_id = ANY(@batches) AND external_id = ANY(@facts)
                    """, new
                {
                    batches = new[] { annualDelivery.ImportId, staleDelivery.ImportId },
                    facts = new[] { personKey, organizationKey, decisionKey, roleKey }
                }, transaction)).ToArray();
                Assert.Equal(8, invalid.Length);
                await db.ExecuteAsync("SELECT ingestion.supersede_observations(@incoming, @invalid)",
                    new { incoming = corrected.BatchId!.Value, invalid }, transaction);
                await transaction.CommitAsync();
            }

            await CheckAsync([second]);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(corrected.BatchId!.Value, source, corrected.Revision), default);
            await projection.ProjectAsync(staleDelivery, default);
            await CheckAsync([second]);
            Assert.True(await projection.RebuildAsync(source, default));
            await CheckAsync([second]);

            await store.WithdrawAsync(source, "observation", quarterly.Document.ExternalId + ":titulaire", default);
            await CheckAsync([], quarterly.Document.ExternalId);
            await projection.ProjectAsync(annualDelivery, default);
            await projection.ProjectAsync(quarterlyDelivery, default);
            Assert.True(await projection.RebuildAsync(source, default));
            await CheckAsync([], quarterly.Document.ExternalId);

            await store.WithdrawAsync(source, "document", quarterly.Document.ExternalId, default);
            await CheckAsync([]);
            Assert.True(await projection.RebuildAsync(source, default));
            await CheckAsync([]);

            async Task<ObservationBatchAccepted> AcceptEditionAsync(ObservationSnapshot edition, string scope)
            {
                var accepted = await store.AcceptAsync(edition, default, scope: scope);
                Assert.Equal("accepted", accepted.Outcome);
                return ObservationBatchAccepted.Create(accepted.BatchId!.Value, source, accepted.Revision);
            }

            async Task CheckAsync((string Key, string Version, string Scope, string Locator)[] proofs,
                string? remainingOrganization = null)
            {
                string[] representative = proofs.Length == 0 ? [] : [proofs[0].Key];
                Assert.Equal(representative, await db.QueryAsync<string>("""
                    SELECT d.external_id FROM read_model.published_identity i
                    JOIN ingestion.document d ON d.id = i.document_id
                    WHERE i.entity_id = @subject
                    """, new { subject }));
                string[] organization = remainingOrganization is null ? representative : [remainingOrganization];
                Assert.Equal(organization, await db.QueryAsync<string>("""
                    SELECT d.external_id FROM read_model.published_identity i
                    JOIN ingestion.document d ON d.id = i.document_id
                    WHERE i.source = @source AND i.source_entity_id = @organizationKey
                    """, new { source, organizationKey }));
                Assert.Equal(organization, await db.QueryAsync<string>("""
                    SELECT d.external_id FROM read_model.published_identity i
                    JOIN ingestion.document d ON d.id = i.document_id
                    JOIN knowledge.reconciliation_candidate_evidence c USING (observation_id)
                    WHERE i.source = @source AND i.source_entity_id = @organizationKey AND c.block_kind = 'name-kind'
                    """, new { source, organizationKey }));
                Assert.Equal(proofs, await db.QueryAsync<(string, string, string, string)>("""
                    SELECT n.document_key, d.version, n.publication_scope, n.locator
                    FROM read_model.nominal_decision n JOIN ingestion.document d ON d.id = n.document_id
                    WHERE n.subject_id = @subject AND n.external_id = @decisionKey
                      AND n.article_id = @articleId AND n.text_id = @textId
                      AND n.signed_on = DATE '2026-09-28' AND n.published_on = DATE '2026-10-02'
                      AND n.effective_on = DATE '2026-10-04'
                    ORDER BY n.revision
                    """, new { subject, decisionKey, articleId, textId }));
                Assert.Equal(proofs.Select((proof, index) => (proof.Key, index == 0)), await db.QueryAsync<(string, bool)>("""
                    SELECT d.external_id, EXISTS (SELECT FROM read_model.position r WHERE r.observation_id = p.observation_id)
                    FROM read_model.supported_position p
                    JOIN ingestion.document d ON d.id = p.document_id
                    WHERE p.person_id = @subject AND p.external_id = @roleKey
                      AND p.title = @roleTitle AND p.effective_from = DATE '2026-10-04'
                    ORDER BY p.revision
                    """, new { subject, roleKey, roleTitle }));
            }
        });

    [PostgreSqlFact]
    public Task LaRepriseVaDeLaCaptureAuRecuSansRefacturerLaLecture() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string holder = "Camille Casdémonstratif";
            const string role = "responsable de la coordination";
            const string appointment = $"Mme {holder} est nommée {role}, à compter du 3 novembre 2026.";
            var snapshot = Stock('a');
            var act = snapshot.Acts.Single();
            var native = act.Facts[0];
            var article = new JorfArticleScope(TextId, SecondArticle, new DateOnly(2026, 11, 2))
            {
                Path = $"jorf/arti/JORF/ARTI/99/00/00/00/03/{SecondArticle}.xml",
                Title = act.Title,
                Segments = [appointment]
            };
            act = act with { Facts = [native], Readings = [article] };
            snapshot = snapshot with { Acts = [act] };
            var raw = new RawFact("Nomination à la coordination", [new(2, appointment)]);
            var nomination = new NormalizedFact(1, "nomination", "affirme", holder, role,
                Date: new("3 novembre 2026", "2026-11-03"));
            using var transport = new BatchReplies(null, JsonSerializer.Serialize(raw),
                JsonSerializer.Serialize(nomination, JsonSerializerOptions.Web));
            using var client = new HttpClient(transport);
            var luna = new LunaResponses(client, "test", "qualification", europe: false);
            var reader = new DocumentExtraction(dataSource, luna);
            const string grant = JorfStock.Authorizations + ":0:";
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Canonical:DocumentAnalysis:Region"] = "Global",
                ["Canonical:DocumentAnalysis:ProjectId"] = "qualification",
                [grant + "Id"] = SecondArticle,
                [grant + "Sha256"] = snapshot.Document.Sha256,
                [grant + "Destination"] = luna.Destination,
                [grant + "Reference"] = "qualification-jorf",
                [grant + "MayUpload"] = "true",
                [grant + "MayPublish"] = "false"
            }).Build();
            using var catalogue = new StockCatalogue();
            var stock = new JorfStock(dataSource, new JorfConnector(catalogue, TimeProvider.System),
                new JorfCatalogueReader(catalogue), configuration, reader);
            var projection = new IdentityProjection(dataSource);
            var baseline = await JorfStock.AcceptAsync(dataSource, snapshot, default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(baseline.BatchId!.Value, "jorf", baseline.Revision), default);
            Task<SnapshotResult?> Resume() => JorfReading.ResumeAsync(dataSource, configuration, reader, [SecondArticle], default);
            var source = JorfReading.BatchSource(dataSource, configuration);
            Task<bool> Drain() => BatchReplies.DrainAsync(dataSource, luna, source);

            // Commit the preceding step, then interrupt the first write of the next one.
            await db.ExecuteAsync("""
                CREATE FUNCTION ingestion.interrupt() RETURNS trigger LANGUAGE plpgsql AS
                    $$ BEGIN RAISE EXCEPTION 'interrupted'; END $$;
                CREATE TRIGGER capture BEFORE INSERT ON knowledge.enrichment_request
                    FOR EACH ROW WHEN (NEW.kind = 'document-facts') EXECUTE FUNCTION ingestion.interrupt();
                CREATE TRIGGER normalization BEFORE UPDATE OF reconciliation ON knowledge.document_analysis_binding
                    FOR EACH ROW WHEN (NEW.reconciliation IS NOT NULL) EXECUTE FUNCTION ingestion.interrupt();
                CREATE TRIGGER admission BEFORE INSERT ON ingestion.batch
                    FOR EACH ROW WHEN (NEW.source = 'jorf' AND NEW.revision = 2) EXECUTE FUNCTION ingestion.interrupt();
                """);
            Assert.Equal("interrupted", (await Assert.ThrowsAsync<PostgresException>(
                () => stock.ImportSnapshotAsync(snapshot, default))).MessageText);
            await db.ExecuteAsync("DROP TRIGGER capture ON knowledge.enrichment_request");
            Assert.Null(await Resume());
            Assert.True(await Drain()); // The first line's HTTP 403 schedules a retry.
            Assert.Null(await Resume());
            Assert.Equal(1, transport.Calls);
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-facts' AND next_attempt_at > statement_timestamp()
                """));
            Assert.Null(await Resume());
            Assert.True(await Drain());
            Assert.Null(await Resume());
            Assert.True(await Drain());
            Assert.Equal("interrupted", (await Assert.ThrowsAsync<PostgresException>(Resume)).MessageText);
            await db.ExecuteAsync("DROP TRIGGER normalization ON knowledge.document_analysis_binding");
            Assert.Null(await Resume());
            const string work = "SELECT outcome FROM knowledge.enrichment_request WHERE kind = 'document-admission'";
            Assert.Equal("publication-pending", await db.QuerySingleAsync<string>(work));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.jorf_decision"));
            Assert.Equal(3, transport.Calls);

            configuration[grant + "MayPublish"] = "true";
            configuration[grant + "Reference"] = "autre-accord";
            Assert.Null(await Resume());
            Assert.Equal(3, transport.Calls);
            configuration[grant + "Reference"] = "qualification-jorf";
            Assert.Equal("interrupted", (await Assert.ThrowsAsync<PostgresException>(Resume)).MessageText);
            await db.ExecuteAsync("DROP TRIGGER admission ON ingestion.batch");

            var next = Stock('b', day: 9);
            next = next with { Acts = [next.Acts.Single() with { Facts = [native] }] };
            var replacement = await JorfStock.AcceptAsync(dataSource, next, default);
            Assert.Equal("accepted", replacement.Outcome);

            Assert.Null(await Resume());
            const string waiting = """
                SELECT outcome, next_attempt_at, coalesce(next_attempt_at > statement_timestamp(), false), admission_event_id
                FROM knowledge.enrichment_request WHERE kind = 'document-admission'
                """;
            var pending = await db.QuerySingleAsync<(string Outcome, DateTime? Due, bool Future, Guid? Receipt)>(waiting);
            Assert.Equal("projection-pending", pending.Outcome);
            Assert.True(pending.Future);
            Assert.Null(pending.Receipt);
            Assert.Null(await Resume());
            Assert.Equal(pending, await db.QuerySingleAsync<(string, DateTime?, bool, Guid?)>(waiting));
            Assert.Equal(3, transport.Calls);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));

            await projection.ProjectAsync(ObservationBatchAccepted.Create(replacement.BatchId!.Value, "jorf", replacement.Revision), default);
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp()
                WHERE kind = 'document-admission' AND outcome = 'projection-pending'
                """));
            var resumed = Assert.IsType<SnapshotResult>(await Resume());
            Assert.Equal("admitted", await db.QuerySingleAsync<string>(work));
            Assert.Equal(resumed.BatchId!.Value, await db.QuerySingleAsync<Guid>("""
                SELECT receipt.import_id FROM knowledge.enrichment_request work
                JOIN events.event_journal receipt ON receipt.event_id = work.admission_event_id
                WHERE work.kind = 'document-admission'
                """));
            Assert.Null(await Resume());
            Assert.Null(await Resume());
            Assert.Equal(3, transport.Calls);
            Assert.Equal(3, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM events.event_journal"));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(resumed.BatchId!.Value, "jorf", resumed.Revision), default);
            Assert.Equal([
                (FirstArticle, snapshot.Document.ExternalId, native.ExtractedRoleTitle),
                (FirstArticle, next.Document.ExternalId, native.ExtractedRoleTitle),
                (SecondArticle, snapshot.Document.ExternalId, role)
            ], await db.QueryAsync<(string, string, string?)>("""
                SELECT article_id, document_key, extracted_role_title FROM read_model.jorf_decision
                ORDER BY article_id, revision
                """));
        });

    private sealed class CollectionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static BatchReplies ReadingReplies(string raw, string normalized, Func<JsonElement, DecisionReview> review,
        string reviewInstructions = DecisionReview.Instructions)
    {
        var stage = 0;
        return new BatchReplies(payload =>
        {
            var instructions = ++stage switch
            {
                1 => DocumentExtraction.Instructions,
                2 => DocumentNormalization.Instructions,
                _ => reviewInstructions
            };
            var actual = payload.GetProperty("instructions").GetString();
            if (instructions == DecisionReview.AppointmentInstructions)
                Assert.Contains(actual, new[] { instructions, DecisionReview.PersonalInstructions });
            else
                Assert.Equal(instructions, actual);
            return stage switch
            {
                1 => raw,
                2 => normalized,
                _ => JsonSerializer.Serialize(review(JsonElement.Parse(payload.GetProperty("input").GetString()!)),
                    JsonSerializerOptions.Web)
            };
        });
    }

    private static object Answer(string text, string status) => new
    {
        model = LunaResponses.Model,
        status,
        output = new[] { new { type = "message", role = "assistant", status, content = new[] { new { type = "output_text", text } } } },
        usage = new { input_tokens = 20, input_tokens_details = new { cached_tokens = 0 }, output_tokens = 32 }
    };

    private sealed class StockBatchReplies(string raw, string minutesRaw, string normalized,
        string title, string heading, string minutesHeading) : HttpMessageHandler
    {
        public sealed record File(int Number, string LocalId, string CustomId, bool FromMinutes, bool Normalization)
        {
            public bool HasErrorFile => !FromMinutes && !Normalization;
        }

        public int Calls { get; private set; }
        public int UnavailableReads { get; private set; }
        public bool CompleteMinutesRaw { get; set; }
        public bool CompleteMinutesNormalization { get; set; }
        public List<File> Uploads { get; } = [];
        public List<File> Submissions { get; } = [];
        public List<string> Deleted { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v1/files")
            {
                var form = Assert.IsType<MultipartFormDataContent>(request.Content);
                var file = Assert.Single(form, part => part.Headers.ContentDisposition?.FileName is not null);
                var localId = Path.GetFileNameWithoutExtension(file.Headers.ContentDisposition!.FileName!.Trim('"'));
                using var line = JsonDocument.Parse(await file.ReadAsStringAsync(token));
                var item = line.RootElement;
                var customId = item.GetProperty("custom_id").GetString()!;
                Assert.True(Guid.TryParseExact(customId, "N", out _));
                Assert.Equal("/v1/responses", item.GetProperty("url").GetString());
                var body = item.GetProperty("body");
                Assert.False(body.TryGetProperty("service_tier", out _));
                var instructions = body.GetProperty("instructions").GetString();
                var normalization = instructions == DocumentNormalization.Instructions;
                Assert.Equal(normalization ? DocumentNormalization.Instructions : DocumentExtraction.Instructions, instructions);
                using var input = JsonDocument.Parse(body.GetProperty("input").GetString()!);
                var passages = normalization
                    ? input.RootElement[0].GetProperty("citations").EnumerateArray().Select(citation => citation.GetString())
                    : input.RootElement.EnumerateArray().Select(passage => passage.GetProperty("texte").GetString());
                var fromMinutes = passages.Contains(minutesHeading);
                if (!fromMinutes)
                    Assert.Contains(normalization ? heading : title, passages);
                if (Calls == 1)
                {
                    Assert.False(fromMinutes || normalization);
                    return new(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromHours(1)) } };
                }
                var upload = new File(Uploads.Count + 1, localId, customId, fromMinutes, normalization);
                Uploads.Add(upload);
                return Json(new { id = $"input-{upload.Number}" });
            }

            if (request.Method == HttpMethod.Post && path == "/v1/batches")
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var batch = payload.RootElement;
                var input = batch.GetProperty("input_file_id").GetString();
                var upload = Assert.Single(Uploads, file => input == $"input-{file.Number}");
                Assert.Equal(upload.LocalId, batch.GetProperty("metadata").GetProperty("demotrack_batch_id").GetString());
                Assert.DoesNotContain(upload, Submissions);
                Submissions.Add(upload);
                return Batch(upload, completed: false);
            }

            if (request.Method == HttpMethod.Get)
            {
                var batch = Submissions.SingleOrDefault(file => path == $"/v1/batches/batch-{file.Number}");
                if (batch is not null)
                    return Batch(batch, completed: !batch.FromMinutes ||
                        (batch.Normalization ? CompleteMinutesNormalization : CompleteMinutesRaw));

                if (Submissions.Any(file => file.HasErrorFile && path == $"/v1/files/error-{file.Number}/content"))
                {
                    UnavailableReads++;
                    return new(HttpStatusCode.ServiceUnavailable);
                }

                var output = Assert.Single(Submissions, file => path == $"/v1/files/output-{file.Number}/content");
                var answer = output.Normalization ? normalized : output.FromMinutes ? minutesRaw : raw;
                var body = Answer(answer + "\n{", "incomplete");
                return Json(new { custom_id = output.CustomId, response = new { status_code = 200, body } });
            }

            if (request.Method == HttpMethod.Delete && path.StartsWith("/v1/files/", StringComparison.Ordinal))
            {
                Deleted.Add(path);
                return Json(new { deleted = true });
            }

            throw new InvalidOperationException($"Unexpected provider request {request.Method} {path}");
        }

        private static HttpResponseMessage Batch(File file, bool completed) => Json(new
        {
            id = $"batch-{file.Number}",
            status = completed ? "completed" : "in_progress",
            input_file_id = $"input-{file.Number}",
            output_file_id = completed ? $"output-{file.Number}" : null,
            error_file_id = completed && file.HasErrorFile ? $"error-{file.Number}" : null,
            metadata = new { demotrack_batch_id = file.LocalId }
        });

        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }

    private sealed class StockCatalogue : HttpMessageHandler, IHttpClientFactory
    {
        public int Checks { get; private set; }
        public string? Interrupted { get; init; }
        public Dictionary<string, byte[]?> Daily { get; } = [];
        public List<string> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var url = request.RequestUri!;
            if (url.AbsoluteUri != JorfConnector.ExportBaseUrl)
            {
                var name = Path.GetFileName(url.LocalPath);
                Requests.Add(name);
                if (name == Interrupted)
                    throw new HttpIOException(HttpRequestError.ResponseEnded);
                var content = Daily.GetValueOrDefault(name);
                return Task.FromResult(new HttpResponseMessage(content is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = content is null ? null : new ByteArrayContent(content)
                });
            }
            Checks++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(string.Join('\n', Daily.Keys.Prepend(Filename).Select(name => $"<a href=\"{name}\">DILA</a>")))
            });
        }
    }

    private static async Task AcceptAndProjectAsync(NpgsqlDataSource dataSource, IdentityProjection projection, JorfSnapshot snapshot)
    {
        var result = await JorfStock.AcceptAsync(dataSource, snapshot, default);
        Assert.Equal("accepted", result.Outcome);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, "jorf", result.Revision), default);
    }

    private static JorfArticleScope FirstScope(JorfAct act) => new(TextId, FirstArticle, new DateOnly(2026, 11, 2))
    {
        Title = act.Title,
        Segments = [act.Facts[0].ContextExcerpt!, act.Facts[0].Excerpt]
    };

    private static JorfSnapshot Appointment(JorfAct act, char fingerprint, int day) => Daily(fingerprint, day) with
    {
        Acts = [act with { Facts = [act.Facts[0]] }],
        ReplacedArticles = [FirstScope(act)]
    };

    private static JorfSnapshot Daily(char fingerprint, int day)
    {
        var filename = $"JORF_202611{day:00}-212854.tar.gz";
        var date = $"2026-11-{day:00}";
        var hash = new string(fingerprint, 64);
        var archiveKey = "jorf:" + hash;
        var document = new SourceDocument($"{archiveKey}:rules:{JorfConnector.ExtractionVersion}", "DILA", "JORF",
            filename, JorfConnector.ExportBaseUrl + filename, "Édition JORF synthétique", "2026-11-13T08:00:00Z",
            date, filename, "Licence ouverte Etalab 2.0", hash);
        return new(document, [], 1, 1, null, archiveKey);
    }

    private static JorfSnapshot Stock(char fingerprint, int day = 8)
    {
        var filename = $"Freemium_jorf_global_202611{day:00}-140000.tar.gz";
        var date = $"2026-11-{day:00}";
        var hash = new string(fingerprint, 64);
        var archiveKey = "jorf:" + hash + ":year:1990-2026";
        var document = new SourceDocument($"{archiveKey}:rules:{JorfConnector.ExtractionVersion}", "DILA", "JORF",
            filename, JorfConnector.ExportBaseUrl + filename, "Stock JORF synthétique", date + "T15:00:00Z",
            date, filename, "Licence ouverte Etalab 2.0", hash);
        var first = new JorfFact("jorf:fact:" + new string('1', 64), "nomination", "Exemple Casfictifun",
            "2026-11-04", FirstArticle, "article 1, segment 2", "Exemple Casfictifun, chargée de mission.",
            "article 1, segment 1", "Sont nommés à compter du 4 novembre 2026", ExtractedRoleTitle: "chargée de mission");
        var second = new JorfFact("jorf:fact:" + new string('2', 64), "nomination", "Exemple Casfictifdeux",
            null, SecondArticle, "article 2, segment 1", "Exemple Casfictifdeux est nommé chargé de projet.");
        var act = new JorfAct("jorf:act:" + TextId, TextId, "TESX2600001D", "Décret portant nominations", "DECRET",
            "https://www.legifrance.gouv.fr/jorf/id/" + TextId, "2026-11-02", "2026-10-28", null, null, [first, second]);
        return new(document, [act], 1, 2, new("stock:1990-2026", new DateOnly(1990, 1, 1), new DateOnly(2026, 11, day)),
            archiveKey);
    }
}
