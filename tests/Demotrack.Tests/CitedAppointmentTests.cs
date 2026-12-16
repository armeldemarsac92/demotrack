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
    public Task RecheckingIncludesAnAcceptedDirectoryAwaitingItsFirstDelivery() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var pending = await store.AcceptAsync(Directory(), default);
            var bulletin = await JorfStock.AcceptAsync(dataSource, Stock(false), default);
            await OfficialAppointmentRecovery.ApplyAsync(dataSource, default);

            var projection = new IdentityProjection(dataSource);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(bulletin.BatchId!.Value,
                JorfConnector.Source, bulletin.Revision), default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(pending.BatchId!.Value,
                DilaConnector.Source, pending.Revision), default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.cited_identity"));
            Assert.True(await projection.RebuildAsync(DilaConnector.Source, default));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.cited_identity"));
        });

    [PostgreSqlFact]
    public Task RecheckingAConflictingArticleRemovesOnlyThePriorDerivedProof() =>
        WithDatabase(async (dataSource, db) =>
        {
            var directory = Directory();
            var earlier = Assert.Single(OfficialAppointments.Directory(directory.Observations)) with { Version = 1 };
            var position = Assert.Single(directory.Observations.OfType<PositionObservation>());
            var conflicting = position.Evidence with { References = [OfficialUrl(AppointmentArticle) + "#" + CessationArticle] };
            directory = directory with
            {
                Observations = [.. directory.Observations.Except([position]), position with { Evidence = conflicting }],
                AssignmentProofs = [earlier]
            };
            var projection = new IdentityProjection(dataSource);
            var (canonical, alias) = await PublishAsync(dataSource, db, new SnapshotStore(dataSource), projection,
                directory: directory);
            await db.ExecuteAsync("UPDATE operations.official_appointment_mapping SET revision = 1");
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));

            await OfficialAppointmentRecovery.ApplyAsync(dataSource, default);
            Assert.Empty(await LinksAsync(db, alias));
            Assert.Equal("nominal_decision", await db.QuerySingleAsync<string>("""
                SELECT o.kind FROM ingestion.assignment_proof p JOIN ingestion.observation o ON o.id = p.observation_id
                """));
            Assert.Equal(conflicting.References, await db.QuerySingleAsync<string[]>(
                "SELECT document_references FROM ingestion.observation WHERE external_id = @DirectoryPosition",
                new { DirectoryPosition }));
            Assert.True(await projection.RebuildAsync(directory.Source, default));
            Assert.Empty(await LinksAsync(db, alias));
        });

    [PostgreSqlFact]
    public Task RetiringAnUnstaffedOfficeReleasesItsNamesakeBeforeRebuild() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var directory = Directory();
            var other = Assert.Single(directory.Observations.OfType<OrganizationObservation>()) with
            {
                Evidence = new("other", "notice 2", "official_record", directory.Document.PublishedOn, []),
                SourceEntityId = "other"
            };
            var (canonical, alias) = await PublishAsync(dataSource, db, store, projection,
                directory: directory with { Observations = [.. directory.Observations, other] });

            Assert.Empty(await LinksAsync(db, alias));
            await store.WithdrawAsync(directory.Source, "observation", other.Evidence.ExternalId, default);
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
            Assert.True(await projection.RebuildAsync(directory.Source, default));
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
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

    [PostgreSqlFact]
    public Task AppointmentInAnotherBulletinNeedsTheMatchingInstitutionOnItsEffectiveDate() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string directorySource = "annuaire-territorial-fictif";
            const string bulletinSource = "bulletin-territorial-fictif";
            const string person = "btf:personne:7";
            const string parent = "btf:direction:1";
            const string otherParent = "btf:direction:2";
            const string office = "btf:service:1";
            const string otherOffice = "btf:service:2";
            const string affiliation = "btf:rattachement:1";
            const string otherAffiliation = "btf:rattachement:2";
            const string assignment = "btf:affectation:1";
            const string otherAssignment = "btf:affectation:2";
            const string decision = "btf:nomination:42";
            const string article = "btf:article:42-1";
            const string institution = "Direction de l’éducation";
            const string service = "Service des études";
            const string role = "Responsable des études";
            const string officeToken = "btf:fonction-titulaire:7-3";
            const string citation = "btf:publication:2026:42:1";
            const string recordUrl = "https://bulletin.example/2026/42#1";
            var observed = new DateOnly(2026, 10, 10);
            var published = new DateOnly(2026, 10, 2);
            var effective = new DateOnly(2026, 10, 4);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);

            ObservationEvidence DirectoryEvidence(string id, params string[] references) =>
                new(id, "notice 7", "official_record", observed, references);
            OrganizationObservation OrganizationAt(string id, string name) =>
                new(DirectoryEvidence(id), id, name, "administrative_service", "public", null, [], []);
            PositionObservation AssignmentAt(string id, string serviceId) =>
                new(DirectoryEvidence(id, recordUrl), person, serviceId, role,
                    "administrative_assignment", "observed_current", AffiliationReference: true);
            ObservationSnapshot Snapshot(string source, char fingerprint, DateOnly publishedOn, Observation[] rows) =>
                new(source, new(source, "1", source, source, $"https://example.test/{source}", "Licence ouverte",
                        new DateTimeOffset(2026, 10, 10, 8, 0, 0, TimeSpan.Zero), publishedOn, new string(fingerprint, 64)),
                    rows, rows.Length, 0, new Dictionary<string, int>());

            var directory = Snapshot(directorySource, 'a', observed,
            [
                new PersonObservation(DirectoryEvidence(person), person, "Camille", "Casfictif"),
                OrganizationAt(parent, institution + " (DE)"),
                OrganizationAt(otherParent, "Direction des sports"),
                OrganizationAt(office, service),
                OrganizationAt(otherOffice, service),
                new RelationshipObservation(DirectoryEvidence(affiliation), office, parent, "PART_OF"),
                new RelationshipObservation(DirectoryEvidence(otherAffiliation), otherOffice, otherParent, "PART_OF"),
                AssignmentAt(otherAssignment, otherOffice),
                AssignmentAt(assignment, office)
            ]) with
            {
                AssignmentProofs = [new(otherAssignment, 1, officeToken, [citation]), new(assignment, 1, officeToken, [citation])]
            };
            var bulletin = Snapshot(bulletinSource, 'b', published,
            [
                new PersonObservation(new(person, "notice 42", "official_record", published, []),
                    person, "Camille", "Casfictif"),
                new NominalDecisionObservation(new(decision, "article 1", "official_decision", published, [recordUrl],
                        SourceRecordId: article), person, "nomination", "btf:texte:42", article, "Décision individuelle",
                    "Extrait du bulletin territorial fictif.", published, EffectiveOn: effective, ExtractedRoleTitle: role)
            ]) with
            {
                Overlapping = true,
                AssignmentProofs = [new(decision, 1, officeToken, [citation], ObservationNames.Normalize(institution), recordUrl)]
            };
            await PublishSnapshotAsync(directory, "");
            await PublishSnapshotAsync(bulletin, "bulletin:42");

            await CheckAsync([(assignment, citation, recordUrl)]);
            await OfficialAppointmentRecovery.ApplyAsync(dataSource, default);
            await RebuildAsync();
            await CheckAsync([(assignment, citation, recordUrl)]);

            await store.WithdrawAsync(directorySource, "observation", affiliation, default);
            await CheckAsync([]);
            await RebuildAsync();
            await CheckAsync([]);

            await PublishAttachmentAsync("édition-publication", 'c', published, office, service);
            await PublishAttachmentAsync("édition-homonyme", 'd', effective, "btf:service:3", service);
            await PublishAttachmentAsync("édition-autre-libellé", 'e', effective, office, "Service des bourses");
            await PublishAttachmentAsync("édition-autre-institution", 'f', effective, office, service,
                otherParent, "Direction des sports");
            await CheckAsync([]);

            const string effectiveEdition = "édition-date-effet";
            await PublishAttachmentAsync(effectiveEdition, '0', effective, office, service);
            await CheckAsync([(assignment, citation, recordUrl)]);
            await RebuildAsync();
            await CheckAsync([(assignment, citation, recordUrl)]);
            await CheckCurrentDirectoryAsync();

            // The other staffed office cites the same decision. Once both offices
            // match the institution, neither assignment can claim the subject.
            await PublishAttachmentAsync("concurrente", '1', effective, otherOffice, service);
            await CheckAsync([]);
            await store.WithdrawAsync(directorySource, "document", "concurrente", default);
            await CheckAsync([(assignment, citation, recordUrl)]);

            await store.WithdrawAsync(directorySource, "document", effectiveEdition, default);
            await CheckAsync([]);
            await RebuildAsync();
            await CheckAsync([]);
            await CheckCurrentDirectoryAsync();

            const string former = "btf:ancien:7";
            await PublishAttachmentAsync("avant", '2', effective.AddDays(-1), former, service, updatedOn: published);
            await PublishAttachmentAsync("correspondance", '4', observed, office, service, alternate: former);
            await CheckAsync([]);
            await PublishAttachmentAsync("réattribué", '6', observed.AddDays(-2), "btf:service:4", "Autre service",
                alternate: former);
            await PublishAttachmentAsync("après", '3', effective.AddDays(1), former, service, updatedOn: published);
            await CheckAsync([]);
            await store.WithdrawAsync(directorySource, "document", "réattribué", default);
            await CheckAsync([(assignment, citation, recordUrl)]);

            await PublishAttachmentAsync("renommé", '5', observed.AddDays(-1), office, "Autre service",
                alternate: "btf:ancien:8");
            await CheckAsync([]);
            await store.WithdrawAsync(directorySource, "document", "renommé", default);
            await CheckAsync([(assignment, citation, recordUrl)]);
            await RebuildAsync();
            await CheckAsync([(assignment, citation, recordUrl)]);
            await store.WithdrawAsync(directorySource, "document", "avant", default);
            await CheckAsync([]);

            Task PublishAttachmentAsync(string edition, char fingerprint, DateOnly date, string officeKey,
                string officeName, string? parentKey = null, string? parentName = null,
                string? alternate = null, DateOnly? updatedOn = null)
            {
                var snapshot = Snapshot(directorySource, fingerprint, date,
                [
                    new InstitutionalAttachmentObservation(new(edition + ":rattachement", "notice de service",
                        "official_record", date, []), officeKey, alternate, officeName, parentKey ?? parent,
                        parentName ?? institution, updatedOn)
                ]);
                return PublishSnapshotAsync(snapshot with
                {
                    Overlapping = true,
                    Document = snapshot.Document with { ExternalId = edition, Url = $"https://example.test/annuaire/{fingerprint}" }
                }, edition);
            }

            async Task PublishSnapshotAsync(ObservationSnapshot snapshot, string scope)
            {
                var accepted = await store.AcceptAsync(snapshot, default, scope: scope);
                Assert.Equal("accepted", accepted.Outcome);
                await projection.ProjectAsync(
                    ObservationBatchAccepted.Create(accepted.BatchId!.Value, snapshot.Source, accepted.Revision), default);
            }

            async Task CheckCurrentDirectoryAsync()
            {
                Assert.Equal(new[] { assignment, otherAssignment }, await db.QueryAsync<string>(
                    "SELECT external_id FROM read_model.position ORDER BY external_id"));
                Assert.Equal(otherAffiliation, Assert.Single(await db.QueryAsync<string>(
                    "SELECT external_id FROM read_model.relationship")));
            }

            async Task RebuildAsync()
            {
                Assert.True(await projection.RebuildAsync(directorySource, default));
                Assert.True(await projection.RebuildAsync(bulletinSource, default));
            }

            async Task CheckAsync((string Assignment, string Citation, string? RecordUrl)[] expected)
            {
                var (key, articleId, subject) = Assert.Single(await db.QueryAsync<(string, string, Guid)>(
                    "SELECT external_id, article_id, subject_id FROM read_model.nominal_decision"));
                Assert.Equal((decision, article), (key, articleId));
                Assert.Equal(expected.Length, (await LinksAsync(db, subject)).Count());
                Assert.Equal(expected, await db.QueryAsync<(string, string, string?)>("""
                    SELECT claim.external_id, link.reference_id, piece.record_url
                    FROM read_model.cited_assignment link
                    JOIN ingestion.observation claim ON claim.id = link.claim_observation_id
                    LEFT JOIN LATERAL read_model.cited_assignment_pieces(link.canonical_id, link.alias_id) piece
                        ON piece.kind = 'appointment'
                    """));
            }
        });

    private static Task<IEnumerable<(Guid CanonicalId, Guid AliasId)>> LinksAsync(NpgsqlConnection db, Guid alias) =>
        db.QueryAsync<(Guid, Guid)>(
            "SELECT canonical_id, alias_id FROM read_model.current_person_link WHERE alias_id = @alias",
            new { alias });

    private static async Task<(Guid Canonical, Guid Alias)> PublishAsync(NpgsqlDataSource dataSource, NpgsqlConnection db,
        SnapshotStore store, IdentityProjection projection, bool includeCessation = false,
        ObservationSnapshot? directory = null)
    {
        directory ??= Directory();
        if (directory.AssignmentProofs.Count == 0)
            directory = directory with { AssignmentProofs = OfficialAppointments.Directory(directory.Observations) };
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
