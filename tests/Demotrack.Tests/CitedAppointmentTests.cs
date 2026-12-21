using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class CitedAppointmentTests
{
    private const string DirectoryPerson = "dila:person:exemple-casfictif";
    private const string DirectoryPosition = "dila:position:etudes";
    private const string DirectoryServiceId = "00000000-0000-4000-8000-000000000001";
    private const string DirectoryService = "dila:org:" + DirectoryServiceId;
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

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var page = await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{canonical}/chronology");
            var role = Assert.Single(page.GetProperty("items").EnumerateArray());
            var appointment = Assert.Single(role.GetProperty("factEvidence").EnumerateArray());
            Assert.Equal("appointment", appointment.GetProperty("kind").GetString());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/canonical/sources/" + appointment.GetProperty("sourceReference").GetString())).StatusCode);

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
    public Task PendingAppointmentRecheckWaitsOnlyForTheOwnerOfAnUnprojectedEdition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var (canonical, alias) = await PublishAsync(dataSource, db, store, projection);
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
            const string otherScope = "other-directory";
            var other = NamedActTests.Publication(DilaConnector.Source, 'b', null);
            var person = Assert.Single(other.Observations.OfType<PersonObservation>());
            var first = await store.AcceptAsync(other, default, scope: otherScope);
            Assert.Equal("accepted", first.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(
                first.BatchId!.Value, other.Source, first.Revision), default);
            var waiting = await db.QuerySingleAsync<Guid>("""
                SELECT id FROM knowledge.identity WHERE source = @Source AND source_entity_id = @SourceEntityId
                """, new { other.Source, person.SourceEntityId });
            Assert.NotEqual(canonical, waiting);
            await db.ExecuteAsync("""
                INSERT INTO knowledge.nominal_evidence_recheck (claimant_id) VALUES (@waiting)
                ON CONFLICT (claimant_id) DO NOTHING
                """, new { waiting });
            // The replacement no longer contains any observation of the waiting holder.
            const string replacement = "dila:person:replacement";
            var next = await store.AcceptAsync(other with
            {
                Document = other.Document with { Sha256 = new string('c', 64), PublishedOn = other.Document.PublishedOn?.AddDays(1) },
                Observations = [new PersonObservation(person.Evidence with { ExternalId = replacement, SourceRecordId = null },
                    replacement, "Jeanne", "Autre")]
            }, default, scope: otherScope);
            Assert.Equal("accepted", next.Outcome);

            var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
            Assert.True(await rechecks.AppointmentsAsync(default));
            Assert.Equal((true, true), await db.QuerySingleAsync<(bool, bool)>("""
                SELECT ready.completed_at IS NOT NULL AND ready.attempts = 1,
                       held.completed_at IS NULL AND held.attempts = 0 AND held.next_attempt_at > now()
                FROM knowledge.nominal_evidence_recheck ready, knowledge.nominal_evidence_recheck held
                WHERE ready.claimant_id = @canonical AND held.claimant_id = @waiting
                """, new { canonical, waiting }));
            Assert.Equal(canonical, await db.QuerySingleAsync<Guid>(
                "SELECT DISTINCT claimant_id FROM knowledge.appointment_evidence_review"));

            await projection.ProjectAsync(ObservationBatchAccepted.Create(
                next.BatchId!.Value, other.Source, next.Revision), default);
            await db.ExecuteAsync("""
                UPDATE knowledge.nominal_evidence_recheck SET next_attempt_at = now() WHERE claimant_id = @waiting
                """, new { waiting });
            Assert.True(await rechecks.AppointmentsAsync(default));
            Assert.Equal("missing_evidence", await db.QuerySingleAsync<string>("""
                SELECT outcome FROM knowledge.appointment_evidence_review WHERE claimant_id = @waiting
                """, new { waiting }));
        });

    [PostgreSqlFact]
    public Task PendingAppointmentRecheckRestoresAClaimAfterWithdrawalWithoutAnotherImport() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var (canonical, alias) = await PublishAsync(dataSource, db, store, new IdentityProjection(dataSource),
                includeCessation: true);
            Assert.Empty(await LinksAsync(db, alias));
            var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
            Assert.True(await rechecks.AppointmentsAsync(default));
            Assert.Empty(await LinksAsync(db, alias));
            Assert.Equal((1, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, completed_at IS NOT NULL AND failed_at IS NULL
                FROM knowledge.nominal_evidence_recheck WHERE claimant_id = @canonical
                """, new { canonical }));
            Assert.False(await rechecks.AppointmentsAsync(default));

            await store.WithdrawAsync(JorfConnector.Source, "document", CessationArticle, default);
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));

            // Simulate an older derived decision that was not reopened by the withdrawal.
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.identity_candidate SET state = 'superseded'
                WHERE method = 'nominal_document' AND rule_version = 3
                  AND claimant_id = @canonical AND subject_id = @alias AND state = 'confirmed'
                """, new { canonical, alias }));
            Assert.Empty(await LinksAsync(db, alias));
            var imports = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch");
            Assert.Equal((0, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, completed_at IS NULL AND failed_at IS NULL AND next_attempt_at <= now()
                FROM knowledge.nominal_evidence_recheck WHERE claimant_id = @canonical
                """, new { canonical }));
            var reviews = await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.appointment_evidence_review WHERE claimant_id = @canonical
                """, new { canonical });

            await db.ExecuteAsync("""
                ALTER TABLE knowledge.appointment_evidence_review
                ADD CONSTRAINT test_recheck_failure CHECK (false) NOT VALID
                """);
            Assert.True(await rechecks.AppointmentsAsync(default));
            Assert.Empty(await LinksAsync(db, alias));
            Assert.Equal(reviews, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.appointment_evidence_review WHERE claimant_id = @canonical
                """, new { canonical }));
            Assert.Equal((1, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, completed_at IS NULL AND failed_at IS NULL AND next_attempt_at > now()
                FROM knowledge.nominal_evidence_recheck WHERE claimant_id = @canonical
                """, new { canonical }));
            Assert.False(await rechecks.AppointmentsAsync(default));

            await db.ExecuteAsync("""
                ALTER TABLE knowledge.appointment_evidence_review DROP CONSTRAINT test_recheck_failure;
                UPDATE knowledge.nominal_evidence_recheck SET next_attempt_at = now() WHERE claimant_id = @canonical
                """, new { canonical });
            Assert.True(await rechecks.AppointmentsAsync(default));
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
            Assert.False(await rechecks.AppointmentsAsync(default));
            Assert.Equal((2, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, completed_at IS NOT NULL AND failed_at IS NULL
                FROM knowledge.nominal_evidence_recheck WHERE claimant_id = @canonical
                """, new { canonical }));
            Assert.Equal("corroborated", await db.QuerySingleAsync<string>("""
                SELECT outcome FROM knowledge.appointment_evidence_review WHERE claimant_id = @canonical
                ORDER BY id DESC LIMIT 1
                """, new { canonical }));
            Assert.Equal(imports, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        });

    [PostgreSqlFact]
    public Task PendingAppointmentRecheckWaitsForAnUntypedNominationWithAnArticleReference() =>
        WithDatabase(async (dataSource, db) =>
        {
            var directory = Directory();
            var position = Assert.Single(directory.Observations.OfType<PositionObservation>());
            directory = directory with
            {
                Observations = [.. directory.Observations.Except([position]), position with
                {
                    Evidence = position.Evidence with { References = [OfficialUrl(AppointmentText) + "#" + AppointmentArticle] }
                }]
            };
            var (canonical, alias) = await PublishAsync(dataSource, db, new SnapshotStore(dataSource),
                new IdentityProjection(dataSource), directory: directory);
            Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));

            // A published appointment mentioning the holder is still available, but its assignment was not typed.
            Assert.Equal(1, await db.ExecuteAsync("""
                DELETE FROM ingestion.assignment_proof proof USING ingestion.nominal_decision_observation decision
                WHERE proof.observation_id = decision.observation_id AND decision.article_id = @AppointmentArticle
                """, new { AppointmentArticle }));
            Assert.Equal("nomination", await db.QuerySingleAsync<string>("""
                SELECT decision_kind FROM read_model.jorf_decision WHERE article_id = @AppointmentArticle
                """, new { AppointmentArticle }));
            Assert.Empty(await LinksAsync(db, alias));

            var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
            Assert.True(await rechecks.AppointmentsAsync(default));
            Assert.Equal("unmapped_assignment", await db.QuerySingleAsync<string>("""
                SELECT outcome FROM knowledge.appointment_evidence_review WHERE claimant_id = @canonical
                ORDER BY id DESC LIMIT 1
                """, new { canonical }));
            Assert.Equal((0, true), await db.QuerySingleAsync<(int, bool)>("""
                SELECT attempts, completed_at IS NULL AND failed_at IS NULL AND next_attempt_at > now()
                FROM knowledge.nominal_evidence_recheck WHERE claimant_id = @canonical
                """, new { canonical }));
            Assert.Empty(await LinksAsync(db, alias));
        });

    [PostgreSqlFact]
    public Task AnArchiveWithoutIdentifiersCanCompleteItsOlderReceiptEvenWithoutAnOpenCandidate() =>
        WithDatabase(async (dataSource, db) =>
        {
            var date = new DateOnly(2026, 11, 6);
            using var provider = new DilaArchiveProvider();
            provider.Add(date, "json", $$"""
                {"service":[{"id":"{{DirectoryServiceId}}","nom":"{{Organization}}","hierarchie":[]},
                  {"id":"00000000-0000-4000-8000-000000000003","nom":"Direction des fonds fictifs",
                   "hierarchie":[{"type_hierarchie":"Service Fils","service":"{{DirectoryServiceId}}"}]}]}
                """);
            var connector = new DilaConnector(provider, TimeProvider.System);
            var (document, rows) = await connector.ReadAttachmentsAsync(date, default);
            var parent = Assert.Single(rows);
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var previous = new ObservationSnapshot(DilaConnector.Source,
                new(document.ExternalId, "rules:2:" + document.Filename, document.Producer, document.Title,
                    document.Url, document.License, DateTimeOffset.UtcNow, date, document.Sha256),
                [new InstitutionalAttachmentObservation(new("attachment", parent.Locator, "official_record", date, []),
                    parent.OfficeKey, null, parent.OfficeName, parent.ParentKey, parent.Institution)],
                1, 0, new Dictionary<string, int>())
            { Overlapping = true };
            await PublishAsync(await store.AcceptAsync(previous, default, scope: "attachments:20261106"));
            const string pending = "SELECT pending FROM ingestion.incomplete_identifier_register";
            Assert.True(await db.QuerySingleAsync<bool>(pending));
            var importer = new DilaObservations(connector, store, dataSource);
            var correction = Assert.IsType<SnapshotResult>(await importer.ImportAttachmentsAsync(date, default));
            Assert.Equal(0, correction.Observations);
            Assert.True(await db.QuerySingleAsync<bool>(pending));
            await PublishAsync(correction);
            Assert.False(await db.QuerySingleAsync<bool>(pending));
            Assert.Single(await db.QueryAsync<long>("SELECT observation_id FROM read_model.institutional_attachment"));
            Assert.Equal("unchanged", (await importer.ImportAttachmentsAsync(date, default))?.Outcome);

            async Task PublishAsync(SnapshotResult accepted)
            {
                Assert.Equal("accepted", accepted.Outcome);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(
                    accepted.BatchId!.Value, DilaConnector.Source, accepted.Revision), default);
            }
        });

    [PostgreSqlFact]
    public Task PublishedIdentifierConflictRevokesTheCitedAppointmentUntilWithdrawal() =>
        CheckArchivedIdentifierConflictAsync(conflictFirst: false);

    [PostgreSqlFact]
    public Task AParentlessIdentifierConflictBlocksTheCitedAppointmentWhenPublishedFirst() =>
        CheckArchivedIdentifierConflictAsync(conflictFirst: true);

    private static Task CheckArchivedIdentifierConflictAsync(bool conflictFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string institution = "Ministère des archives fictives";
            const string legacyId = "970000001";
            const string legacyService = "http://lannuaire.service-public.fr/" + legacyId;
            const string legacyMinistry = "http://lannuaire.service-public.fr/970000002";
            const string rivalId = "00000000-0000-4000-8000-000000000002";
            const string rivalName = "Service des inventaires";
            var before = new DateOnly(2026, 11, 3);
            var after = new DateOnly(2026, 11, 5);
            var unique = new DateOnly(2026, 11, 6);
            var conflict = new DateOnly(2026, 11, 7);
            using var provider = new DilaArchiveProvider();
            foreach (var date in new[] { before, after })
                provider.Add(date, "rdf", $$"""
                    <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"
                             xmlns:rdfs="http://www.w3.org/2000/01/rdf-schema#"
                             xmlns:df="http://www.df.gouv.fr/administration_francaise/annuaire#"
                             xmlns:bo="http://www.mondeca.com/system/basicontology#">
                      <!-- Édition {{date:yyyy-MM-dd}} -->
                      <rdf:Description rdf:about="{{legacyService}}">
                        <rdfs:label>{{Organization}}</rdfs:label>
                        <df:ministereDeRattachement rdf:resource="urn:autorite:fictive"/>
                        <bo:updated_the>2026-10-29</bo:updated_the>
                      </rdf:Description>
                      <rdf:Description rdf:about="urn:autorite:fictive">
                        <rdfs:label>{{institution}} &lt;&lt; tutelle</rdfs:label>
                        <bo:updated_the>2026-10-29</bo:updated_the>
                      </rdf:Description>
                      <rdf:Description rdf:about="{{legacyMinistry}}">
                        <rdfs:label>{{institution}}</rdfs:label>
                        <df:ministereDeRattachement rdf:resource="urn:autorite:fictive"/>
                        <bo:updated_the>2026-10-29</bo:updated_the>
                      </rdf:Description>
                    </rdf:RDF>
                    """);

            var offices = $$"""{"id":"{{DirectoryServiceId}}","nom":"{{Organization}}","itm_identifiant":"{{legacyId}}","hierarchie":[]}""";
            var rival = $$"""{"id":"{{rivalId}}","nom":"{{rivalName}}","itm_identifiant":{{legacyId}},"hierarchie":[]}""";
            var child = $$"""{"type_hierarchie":"Service Fils","service":"{{DirectoryServiceId}}"}""";
            var rivalChild = $$"""{"type_hierarchie":"Service Fils","service":"{{rivalId}}"}""";
            provider.Add(unique, "json", JsonEdition(offices, child));
            provider.Add(conflict, "json", JsonEdition(offices + "," + rival,
                conflictFirst ? child : child + "," + rivalChild));

            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var (canonical, alias) = await PublishAsync(dataSource, db, store, projection, appointmentInstitution: institution);
            var importer = new DilaObservations(new DilaConnector(provider, TimeProvider.System), store, dataSource);
            await ImportAsync(before);
            await ImportAsync(after);
            Assert.Empty(await LinksAsync(db, alias));

            if (conflictFirst)
                await ImportAsync(conflict);
            await ImportAsync(unique);
            if (!conflictFirst)
            {
                await CheckLinkedAsync();
                await ImportAsync(conflict);
            }
            Assert.Empty(await LinksAsync(db, alias));
            Assert.Equal(new[] { DirectoryService, "dila:org:" + rivalId }, await db.QueryAsync<string>("""
                SELECT a.office_key FROM read_model.institutional_attachment a
                JOIN ingestion.observation o ON o.id = a.observation_id
                WHERE a.observed_on = CAST(@date AS date) AND a.alternate_key = @legacyService
                  AND a.parent_key IS NULL AND a.institution IS NULL
                  AND o.locator LIKE '%itm_identifiant 970000001%'
                ORDER BY a.office_key
                """, new { date = conflict.ToDateTime(TimeOnly.MinValue), legacyService }));
            Assert.True(await projection.RebuildAsync(DilaConnector.Source, default));
            Assert.Empty(await LinksAsync(db, alias));

            await store.WithdrawAsync(DilaConnector.Source, "document", Filename(conflict) + ".json", default);
            await CheckLinkedAsync();
            Assert.True(await projection.RebuildAsync(DilaConnector.Source, default));
            await CheckLinkedAsync();

            static string JsonEdition(string services, string children) => $$"""
                {"service":[{{services}},
                  {"id":"00000000-0000-4000-8000-000000000003","nom":"Direction des fonds fictifs","hierarchie":[{{children}}]}]}
                """;

            async Task ImportAsync(DateOnly date)
            {
                var result = Assert.IsType<SnapshotResult>(await importer.ImportAttachmentsAsync(date, default));
                Assert.Equal("accepted", result.Outcome);
                var batch = result.BatchId!.Value;
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, DilaConnector.Source, result.Revision),
                    default);
            }

            async Task CheckLinkedAsync()
            {
                Assert.Equal((canonical, alias), Assert.Single(await LinksAsync(db, alias)));
                Assert.Equal(new[] { Filename(before) + ".rdf", Filename(after) + ".rdf", Filename(unique) + ".json" },
                    await db.QueryAsync<string>("""
                        SELECT d.external_id FROM read_model.cited_assignment_pieces(@canonical, @alias) piece
                        JOIN ingestion.observation o ON o.id = piece.observation_id
                        JOIN ingestion.batch b ON b.id = o.batch_id
                        JOIN ingestion.document d ON d.id = b.document_id
                        WHERE piece.kind IN ('attachment', 'identifier') ORDER BY piece.ordinal
                        """, new { canonical, alias }));
            }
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
            await PublishAttachmentAsync("concurrente", '1', effective, otherOffice, service, beforeProjection: async () =>
            {
                var rechecks = new IdentityEvidenceRechecks(dataSource, NullLogger<IdentityEvidenceRechecks>.Instance);
                Assert.True(await rechecks.AppointmentsAsync(default));
                Assert.True(await db.QuerySingleAsync<bool>("""
                    SELECT attempts = 0 AND completed_at IS NULL AND next_attempt_at > now()
                    FROM knowledge.nominal_evidence_recheck
                    """));
                Assert.Empty(await db.QueryAsync<int>("SELECT 1 FROM knowledge.appointment_evidence_review"));
            });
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

            await PublishAttachmentAsync("partagé", '7', observed, "btf:service:5", "Autre service",
                alternate: former, competing: true);
            await CheckAsync([]);
            await store.WithdrawAsync(directorySource, "document", "partagé", default);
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
                string? alternate = null, DateOnly? updatedOn = null, bool competing = false,
                Func<Task>? beforeProjection = null)
            {
                InstitutionalAttachmentObservation Row(string key, string name) =>
                    new(new(edition + ":" + key, "notice de service", "official_record", date, []),
                        key, alternate, name, alternate is null ? parentKey ?? parent : null,
                        alternate is null ? parentName ?? institution : null, updatedOn);
                var snapshot = Snapshot(directorySource, fingerprint, date, competing
                    ? [Row(office, service), Row(officeKey, officeName)] : [Row(officeKey, officeName)]);
                return PublishSnapshotAsync(snapshot with
                {
                    Overlapping = true,
                    Document = snapshot.Document with { ExternalId = edition, Url = $"https://example.test/annuaire/{fingerprint}" }
                }, edition, beforeProjection);
            }

            async Task PublishSnapshotAsync(ObservationSnapshot snapshot, string scope, Func<Task>? beforeProjection = null)
            {
                var accepted = await store.AcceptAsync(snapshot, default, scope: scope);
                Assert.Equal("accepted", accepted.Outcome);
                if (beforeProjection is not null)
                    await beforeProjection();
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
        ObservationSnapshot? directory = null, string? appointmentInstitution = null)
    {
        directory ??= Directory();
        if (directory.AssignmentProofs.Count == 0)
            directory = directory with { AssignmentProofs = OfficialAppointments.Directory(directory.Observations) };
        await ProjectAsync(directory.Source, await store.AcceptAsync(directory, default));
        await ProjectAsync(JorfConnector.Source,
            await JorfStock.AcceptAsync(dataSource, Stock(includeCessation, appointmentInstitution), default));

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
        var observed = new DateOnly(2026, 11, 10);
        var document = new ObservationDocument("annuaire-test", "1", "DILA", "Annuaire fictif",
            "https://example.test/annuaire", "Licence ouverte", new DateTimeOffset(2026, 11, 10, 8, 0, 0, TimeSpan.Zero),
            observed, new string('a', 64));
        ObservationEvidence Evidence(string id) => new(id, "notice 1", "official_record", observed, []);
        return new(DilaConnector.Source, document,
            [
                new PersonObservation(Evidence(DirectoryPerson), DirectoryPerson, "Exemple", "Casfictif"),
                new OrganizationObservation(Evidence(DirectoryService), DirectoryService, Organization, "administrative_service",
                    "public", null, [], []),
                new PositionObservation(Evidence(DirectoryPosition) with { References = [OfficialUrl(AppointmentText)] },
                    DirectoryPerson, DirectoryService, Title, "administrative_assignment", "observed_current",
                    AffiliationReference: true)
            ],
            1, 0, new Dictionary<string, int> { ["position"] = 1 });
    }

    private static JorfSnapshot Stock(bool includeCessation, string? appointmentInstitution = null)
    {
        const string filename = "Freemium_jorf_global_20261108-140000.tar.gz";
        var hash = new string('b', 64);
        var archive = "jorf:" + hash + ":year:1990-2026";
        var document = new SourceDocument($"{archive}:rules:{JorfConnector.ExtractionVersion}", "DILA", "JORF",
            filename, JorfConnector.ExportBaseUrl + filename, "Stock JORF fictif", "2026-11-08T15:00:00Z",
            "2026-11-08", filename, "Licence ouverte", hash);
        var institution = appointmentInstitution is null ? "" : $" au sein du {appointmentInstitution}";
        List<JorfAct> acts =
        [
            Act(AppointmentText, AppointmentArticle, '1', "Décret portant nomination", "nomination",
                "2026-11-02", "2026-11-04",
                $"Mme Exemple Casfictif est nommée sous-directrice des études{institution} à compter du 4 novembre 2026.")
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

    private static string Filename(DateOnly date) =>
        FormattableString.Invariant($"dila_refOrga_admin_Etat_fr_{date:yyyyMMdd}");

    private sealed class DilaArchiveProvider : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, byte[]> archives = [];

        public void Add(DateOnly date, string format, string content)
        {
            var name = Filename(date);
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var writer = new StreamWriter(zip.CreateEntry(name + "." + format).Open()))
                writer.Write(content);
            archives.Add(name + ".zip", buffer.ToArray());
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archives[Path.GetFileName(request.RequestUri!.AbsolutePath)])
            });
    }
}
