using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class CitedAppointmentTests
{
    private const string DirectoryPerson = "dila:person:exemple-casfictif";
    private const string DirectoryPosition = "dila:position:etudes";
    private const string AppointmentText = "JORFTEXT990000000011";
    private const string AppointmentArticle = "JORFARTI990000000012";
    private const string CessationText = "JORFTEXT990000000013";
    private const string CessationArticle = "JORFARTI990000000014";
    private const string Title = "Sous-directrice";
    private const string Organization = "Sous-direction des études";

    [PostgreSqlFact]
    public Task CitedAppointmentLinksTheDecisionSubjectUntilTheDirectoryAssignmentIsWithdrawn() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var (canonical, alias) = await PublishAsync(dataSource, db, store, projection);

            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));

            await store.WithdrawAsync(DilaConnector.Source, "observation", DirectoryPosition, default);
            Assert.Empty(await LinksAsync(db, alias));
            Assert.True(await projection.RebuildAsync(DilaConnector.Source, default));
            Assert.Empty(await LinksAsync(db, alias));
        });

    [PostgreSqlFact]
    public Task LaterCessationBlocksTheCitedAppointmentUntilTheCessationIsWithdrawnAndReplayed() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var (canonical, alias) = await PublishAsync(dataSource, db, store, projection, includeCessation: true);

            Assert.Equal("fin_fonctions", await db.QuerySingleAsync<string>(
                "SELECT decision_kind FROM read_model.jorf_decision WHERE article_id = @CessationArticle",
                new { CessationArticle }));
            Assert.Empty(await LinksAsync(db, alias));

            await store.WithdrawAsync(JorfConnector.Source, "document", CessationArticle, default);
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
            Assert.True(await projection.RebuildAsync(JorfConnector.Source, default));
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
        });

    private static Task<IEnumerable<(Guid CanonicalId, Guid AliasId)>> LinksAsync(NpgsqlConnection db, Guid alias) =>
        db.QueryAsync<(Guid, Guid)>(
            "SELECT canonical_id, alias_id FROM read_model.current_person_link WHERE alias_id = @alias",
            new { alias });

    private static async Task<(Guid Canonical, Guid Alias)> PublishAsync(NpgsqlDataSource dataSource, NpgsqlConnection db,
        SnapshotStore store, IdentityProjection projection, bool includeCessation = false)
    {
        var directory = Directory();
        await ProjectAsync(directory.Source, await store.AcceptAsync(directory, default));
        await ProjectAsync(JorfConnector.Source, await JorfStock.AcceptAsync(dataSource, Stock(includeCessation), default));

        var canonical = await db.QuerySingleAsync<Guid>("""
            SELECT entity_id FROM read_model.identity WHERE source = @source AND source_entity_id = @DirectoryPerson
            """, new { source = directory.Source, DirectoryPerson });
        var alias = await db.QuerySingleAsync<Guid>("""
            SELECT subject_id FROM read_model.jorf_decision WHERE article_id = @AppointmentArticle
            """, new { AppointmentArticle });
        Assert.NotEqual(canonical, alias);
        return (canonical, alias);

        async Task ProjectAsync(string source, SnapshotResult result)
        {
            Assert.Equal("accepted", result.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, source, result.Revision), default);
        }
    }

    private static ObservationSnapshot Directory()
    {
        const string organization = "dila:service:etudes";
        var observed = new DateOnly(2026, 11, 10);
        var document = new ObservationDocument("annuaire-test", "1", "DILA", "Annuaire fictif",
            "https://example.test/annuaire", "Licence ouverte", new DateTimeOffset(2026, 11, 10, 8, 0, 0, TimeSpan.Zero),
            observed, new string('a', 64));
        ObservationEvidence Evidence(string id) => new(id, "notice 1", "official_record", observed, []);
        return new(DilaConnector.Source, document,
            [
                new PersonObservation(Evidence(DirectoryPerson), DirectoryPerson, "Exemple", "Casfictif"),
                new OrganizationObservation(Evidence(organization), organization, Organization, "administrative_service",
                    "public", null, [], []),
                new PositionObservation(Evidence(DirectoryPosition) with { References = [OfficialUrl(AppointmentText)] },
                    DirectoryPerson, organization, Title, "administrative_assignment", "observed_current",
                    AffiliationReference: true)
            ],
            1, 0, new Dictionary<string, int> { ["position"] = 1 });
    }

    private static JorfSnapshot Stock(bool includeCessation)
    {
        const string filename = "Freemium_jorf_global_20261108-140000.tar.gz";
        var hash = new string('b', 64);
        var archive = "jorf:" + hash + ":year:1990-2026";
        var document = new SourceDocument($"{archive}:rules:{JorfConnector.ExtractionVersion}", "DILA", "JORF",
            filename, JorfConnector.ExportBaseUrl + filename, "Stock JORF fictif", "2026-11-08T15:00:00Z",
            "2026-11-08", filename, "Licence ouverte", hash);
        List<JorfAct> acts =
        [
            Act(AppointmentText, AppointmentArticle, '1', "Décret portant nomination", "nomination",
                "2026-11-02", "2026-11-04",
                "Mme Exemple Casfictif est nommée sous-directrice des études à compter du 4 novembre 2026.")
        ];
        if (includeCessation)
            acts.Add(Act(CessationText, CessationArticle, '2', "Décret portant cessation de fonctions", "fin_fonctions",
                "2026-11-06", "2026-11-06",
                "Il est mis fin aux fonctions de Mme Exemple Casfictif en qualité de sous-directrice des études à compter du 6 novembre 2026, à sa demande."));

        return new(document, acts, acts.Count, acts.Count,
            new("stock:1990-2026", new DateOnly(1990, 1, 1), new DateOnly(2026, 11, 8)), archive);
    }

    private static JorfAct Act(string text, string article, char fingerprint, string title, string kind,
        string published, string effective, string excerpt) =>
        new("jorf:act:" + text, text, null, title, "DECRET", OfficialUrl(text), published, published, null, null,
            [new JorfFact("jorf:fact:" + new string(fingerprint, 64), kind, "Exemple Casfictif", effective, article,
                "article 1, segment 1", excerpt, ExtractedRoleTitle: "sous-directrice des études")]);

    private static string OfficialUrl(string text) => "https://www.legifrance.gouv.fr/jorf/id/" + text;
}
