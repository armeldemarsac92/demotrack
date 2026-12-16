using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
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

            var pick = await JorfStock.AcceptAsync(dataSource, snapshot, default, [FirstArticle]);
            Assert.Equal("accepted", pick.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(pick.BatchId!.Value, "jorf", pick.Revision), default);
            await new SnapshotStore(dataSource).WithdrawAsync("jorf", "document", FirstArticle, default);
            Assert.Equal("withdrawn", (await JorfStock.AcceptAsync(dataSource, snapshot, default, [FirstArticle])).Outcome);
            Assert.Equal("jorf:decision:" + secondFact.Id, await db.QuerySingleAsync<string>(decisions));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal("jorf:decision:" + secondFact.Id, await db.QuerySingleAsync<string>(decisions));
        });

    [PostgreSqlFact]
    public Task UnStockVideOuUneSelectionSurUneAutreEmpreinteNeRemplacePasLeStock() =>
        WithDatabase(async (dataSource, db) =>
        {
            var snapshot = Stock('a');
            Assert.Equal("accepted", (await JorfStock.AcceptAsync(dataSource, snapshot, default)).Outcome);

            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                Stock('b', day: 9) with { Acts = [], Texts = 0, Articles = 0 }, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                Stock('b'), default, [FirstArticle]));
            await Assert.ThrowsAsync<InvalidDataException>(() => JorfStock.AcceptAsync(dataSource,
                Stock('b') with { Stock = new("stock:2026", new DateOnly(2026, 1, 1), snapshot.Stock!.End) }, default));
            Assert.Equal("unchanged", (await JorfStock.AcceptAsync(dataSource, snapshot, default)).Outcome);
            Assert.Single(await db.QueryAsync<string>("SELECT source FROM events.event_journal WHERE source = 'jorf'"));
        });

    [PostgreSqlFact]
    public Task LeRetraitDuPremierStockConserveLeSujetEtLaPreuveDuSecond() =>
        WithDatabase(async (dataSource, db) =>
        {
            var projection = new IdentityProjection(dataSource);
            var store = new SnapshotStore(dataSource);
            var original = Stock('a');
            var next = Stock('b', day: 9);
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
            await store.WithdrawAsync("jorf", "document", original.ArchiveKey!, default);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(subjects));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT min(revision) FROM read_model.jorf_decision"));

            await store.WithdrawAsync("jorf", "document", $"jorf:{next.Document.Sha256}:year:2026:rules:8", default);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(subjects));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.jorf_decision"));
            Assert.Empty(await db.QueryAsync<string>("SELECT filename FROM read_model.jorf_coverage"));
        });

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
