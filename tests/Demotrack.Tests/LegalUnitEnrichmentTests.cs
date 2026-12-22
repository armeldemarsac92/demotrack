using System.Net;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class LegalUnitEnrichmentTests
{
    private const string Siren = "123456782";
    private const string VerifiedHolder = "123456790";
    private const string UnverifiedHolder = "123456808";

    [PostgreSqlFact]
    public Task DeuxAttestationsDemandentUneSeuleInscriptionEtReutilisentLeStock() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            using var provider = new Register();
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);

            Assert.Equal("unattested", await worker.ImportAsync(Siren, default));
            await Publish(store, projection, Attestation("dila"));
            await Publish(store, projection, Attestation("lobbying"));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.False(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.enrichment_request"));
            // The operator can reopen a spent retry budget without resetting a live lease.
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET attempts = 6, next_attempt_at = NULL, outcome = 'provider-error'
                """);
            Assert.Equal("checked", await worker.ImportAsync(Siren, default));
            Assert.Equal("checked", await worker.ImportAsync(Siren, default));
            Assert.Null(await worker.ProcessNextAsync(default));
            var message = await db.QuerySingleAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source", revision AS "Revision",
                       contract_version AS "ContractVersion"
                FROM events.event_journal WHERE source = 'entreprises'
                """);
            await projection.ProjectAsync(message, default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.organization_registration"));
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.identity_candidate
                WHERE method = 'exact_legal_unit_siren' AND state = 'confirmed'
                """));

            // Even a due request must first recheck the locally accepted edition.
            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET next_attempt_at = now()");
            Assert.Equal("checked", await worker.ProcessNextAsync(default));
            await projection.RebuildAsync("dila", default);
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal(1, provider.Calls);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.legal_unit_observation"));

            await store.WithdrawAsync("entreprises", "document", "annuaire:siren:" + Siren, default);
            Assert.Equal("superseded", await db.QuerySingleAsync<string>("SELECT state FROM knowledge.identity_candidate"));
            Assert.True(await projection.RebuildAsync("entreprises", default));
            Assert.Null(await worker.ProcessNextAsync(default));
        });

    [PostgreSqlFact]
    public Task UneNouvelleFamilleDistingueLaDemandeLaPublicationEtLaRevueRne() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            await Publish(store, new IdentityProjection(dataSource), Attestation("dila", VerifiedHolder));
            await db.ExecuteAsync($"""
                INSERT INTO ingestion.source (key) VALUES ('test-registry');
                CREATE OR REPLACE VIEW knowledge.directory_contribution AS
                SELECT * FROM knowledge.organization_contribution
                UNION ALL
                SELECT 'test-registry', batch_id, document_id, observation_id, item.siren,
                       ARRAY['siren:' || item.siren], 17, item.can_request, item.can_publish, false, false
                FROM knowledge.organization_contribution AS proof
                CROSS JOIN (VALUES ('{Siren}', true, false), ('{UnverifiedHolder}', false, true))
                    AS item(siren, can_request, can_publish)
                WHERE proof.source = 'dila'
                """);

            using var provider = new Register();
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal("checked", await worker.ImportAsync(Siren, default));
            Assert.Equal("unattested", await worker.ImportAsync(UnverifiedHolder, default));
            Assert.Equal(17, await db.QuerySingleAsync<int>("""
                SELECT priority FROM knowledge.enrichment_request
                WHERE kind = 'entreprises' AND request_key = @siren
                """, new { siren = Siren }));

            const string visible = "SELECT ingestion.legal_unit_has_public_attestation(@siren)";
            Assert.False(await db.QuerySingleAsync<bool>(visible, new { siren = Siren }));
            Assert.True(await db.QuerySingleAsync<bool>(visible, new { siren = UnverifiedHolder }));
            Assert.False(await db.QuerySingleAsync<bool>("SELECT ingestion.rne_scope_has_evidence(@siren)",
                new { siren = UnverifiedHolder }));

            await store.WithdrawAsync("dila", "document", "dila", default);
            Assert.False(await db.QuerySingleAsync<bool>(visible, new { siren = UnverifiedHolder }));
            Assert.Equal("unattested", await worker.ImportAsync(Siren, default));
            Assert.Equal(1, provider.Calls);
        });

    [PostgreSqlFact]
    public Task LeDossierRneResteEnRevueEtUneRestrictionMasqueSonEdition() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var holders = Attestation("lobbying", VerifiedHolder);
            await Publish(store, projection, Attestation("dila"));
            await Publish(store, projection, holders with
            {
                Observations = [.. holders.Observations, .. Attestation("lobbying", UnverifiedHolder, 1).Observations],
                Received = 2
            });

            using var provider = new RneProvider();
            var clock = TimeProvider.System;
            using var registry = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, clock), clock);
            Assert.Equal("checked", await registry.ImportAsync(VerifiedHolder, default));
            await projection.ProjectAsync(await db.QuerySingleAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source", revision AS "Revision",
                       contract_version AS "ContractVersion"
                FROM events.event_journal WHERE source = 'entreprises'
                """), default);
            Assert.Equal(VerifiedHolder, await db.QuerySingleAsync<string>("""
                SELECT siren FROM read_model.verified_legal_unit_registration
                """));

            var authorized = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Inpi:Username"] = "test",
                ["Inpi:Password"] = "test"
            }).Build();
            RneImport Importer(IConfiguration configuration) => new(dataSource, new EntrepriseConnector(provider, clock),
                new InpiConnector(provider, configuration, clock));
            Task Project(SnapshotResult result) => projection.ProjectAsync(
                ObservationBatchAccepted.Create(result.BatchId!.Value, "inpi", result.Revision), default);

            var importer = Importer(authorized);
            var accepted = await importer.ImportAsync(Siren, default);
            Assert.Equal("accepted", accepted.Outcome);
            Assert.Equal(2, accepted.Observations);
            await Project(accepted);
            const string review = """
                SELECT kind, locator FROM ingestion.current_documentary_review
                WHERE source = 'inpi' AND publication_scope = @Siren ORDER BY kind
                """;
            Assert.Equal(new[]
            {
                ("registry_mandate", "$.content.personneMorale.composition.pouvoirs[0]"),
                ("registry_unit", "$.content.personneMorale")
            }, await db.QueryAsync<(string Kind, string Locator)>(review, new { Siren }));
            Assert.Equal((Siren, VerifiedHolder, "30", "2025-01-15"),
                await db.QuerySingleAsync<(string, string, string, string)>("""
                    SELECT mandate.registered_siren, mandate.holder_siren, mandate.role_code, mandate.effective_date::text
                    FROM ingestion.current_documentary_review AS review
                    JOIN ingestion.registry_mandate_observation AS mandate ON mandate.observation_id = review.id
                    WHERE review.source = 'inpi' AND review.publication_scope = @Siren
                    """, new { Siren }));
            Assert.False(await db.QuerySingleAsync<bool>("""
                SELECT EXISTS (
                    SELECT FROM ingestion.public_observation AS proof JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
                    WHERE batch.source = 'inpi'
                    UNION ALL SELECT FROM read_model.identity WHERE source = 'inpi'
                    UNION ALL SELECT FROM read_model.graph_relation WHERE source = 'inpi'
                )
                """));
            Assert.Equal("unchanged", (await importer.ImportAsync(Siren, default)).Outcome);

            var mandateKey = await db.QuerySingleAsync<string>(
                "SELECT external_id FROM ingestion.current_documentary_review WHERE kind = 'registry_mandate'");
            await store.WithdrawAsync("inpi", "observation", mandateKey, default);
            provider.Edition = "2025-02-02";
            var renewed = await importer.ImportAsync(Siren, default);
            Assert.Equal(1, renewed.Observations);
            await Project(renewed);
            Assert.Equal("registry_unit", await db.QuerySingleAsync<string>(review, new { Siren }));

            await store.WithdrawAsync("inpi", "document", "https://recherche-entreprises.api.gouv.fr/search?q=" + Siren, default);
            provider.Diffusion = "P";
            var restricted = await Importer(new ConfigurationBuilder().Build()).ImportAsync(Siren, default);
            Assert.Equal("accepted", restricted.Outcome);
            Assert.Empty(await db.QueryAsync(review, new { Siren }));
            await Project(restricted);
            Assert.Empty(await db.QueryAsync(review, new { Siren }));

            provider.Diffusion = "O";
            provider.Edition = "2025-01-30";
            Assert.Equal("superseded", (await importer.ImportAsync(Siren, default)).Outcome);
            Assert.True(await projection.RebuildAsync("inpi", default));
            Assert.Empty(await db.QueryAsync(review, new { Siren }));
        });

    [PostgreSqlFact]
    public Task LeNomExactDansLeRegistreResteUnePisteSansNouvelleRelation() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            using var provider = new Register();
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);

            await Publish(store, projection, EmployerMention());
            await Publish(store, projection, Attestation("lobbying"));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.False(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.Equal("checked", await worker.ProcessNextAsync(default));
            var registration = await db.QuerySingleAsync<ObservationBatchAccepted>("""
                SELECT event_id AS "EventId", import_id AS "ImportId", source AS "Source", revision AS "Revision",
                       contract_version AS "ContractVersion"
                FROM events.event_journal WHERE source = 'entreprises'
                """);
            await projection.ProjectAsync(registration, default);

            var mention = await db.QuerySingleAsync<Guid>("""
                SELECT entity_id FROM read_model.identity WHERE source = 'hatvp' AND kind = 'organization'
                """);
            var identities = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity");
            var relations = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_relation");
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal("awaiting-evidence", await worker.ProcessNextAsync(default));
            Assert.Equal(1, provider.Calls);
            Assert.Equal(identities, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.identity"));
            Assert.Equal(relations, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.graph_relation"));
            Assert.Empty(await db.QueryAsync("""
                SELECT FROM knowledge.identity_candidate
                WHERE state = 'confirmed' AND (claimant_id = @mention OR subject_id = @mention)
                """, new { mention }));
            Assert.Equal(mention, await db.QuerySingleAsync<Guid>("""
                SELECT organization_id FROM read_model.position WHERE source = 'hatvp' AND position_kind = 'professional'
                """));
        });

    [PostgreSqlFact]
    public Task DeuxEmployeursHomonymesNeDeclenchentAucuneImportation() =>
        WithDatabase(async (dataSource, db) =>
        {
            using var provider = new Register(nameSearchResponse: """
                {"total_results":2,"results":[
                    {"siren":"123456782","statut_diffusion":"O","nom_raison_sociale":"Atelier","nature_juridique":"5710"},
                    {"siren":"123456790","statut_diffusion":"O","nom_raison_sociale":"Atelier","nature_juridique":"5710"}
                ]}
                """);
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            await Publish(new SnapshotStore(dataSource), new IdentityProjection(dataSource), EmployerMention());

            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal("ambiguous", await worker.ProcessNextAsync(default));
            Assert.Equal(0, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal(1, provider.Calls);
            Assert.Empty(await db.QueryAsync("SELECT FROM events.event_journal WHERE source = 'entreprises'"));
            Assert.Empty(await db.QueryAsync("SELECT FROM knowledge.identity_candidate WHERE state = 'confirmed'"));
        });

    private const string FirstPage = """
        {"total_results":6,"page":1,"per_page":5,"results":[
            {"siren":"123456816","statut_diffusion":"P","nature_juridique":"5710"},
            {"siren":"123456790","statut_diffusion":"O","nature_juridique":"1000"},
            {"siren":"123456791","statut_diffusion":"O","nature_juridique":"5710"},
            {"siren":"123456800","statut_diffusion":"P","nature_juridique":"5710"},
            {"siren":"123456810","statut_diffusion":"P","nature_juridique":"5710"}
        ]}
        """;
    private const string LastPage = """
        {"total_results":6,"page":2,"per_page":5,"results":[
            {"siren":"123456808","statut_diffusion":"O","nature_juridique":"5710"}
        ]}
        """;

    [PostgreSqlFact]
    public Task LaSixiemeSocieteEstRetrouveeApresInterruptionEtLimitationDuFournisseur() =>
        WithDatabase(async (dataSource, db) =>
        {
            using var provider = new Register(nameSearchResponse: FirstPage);
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            await Publish(new SnapshotStore(dataSource), new IdentityProjection(dataSource), EmployerMention());
            // The first page had a lower rank among several employers. Only this one needs page two.
            Assert.Equal(1, await db.ExecuteAsync("""
                INSERT INTO knowledge.enrichment_request
                    (kind, request_key, input_revision, admission_event_id, priority, documentary_input)
                SELECT 'entreprises', request_key, revision, event_id, -2, fingerprint FROM knowledge.employer_input
                """));
            Assert.Equal("partial", await worker.ProcessNextAsync(default));
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT priority = -2 AND admission_event_id IS NOT NULL FROM knowledge.enrichment_request
                """));

            await db.ExecuteAsync("UPDATE knowledge.enrichment_request SET attempts = 5");
            using var limited = new Register(nameSearchResponse: LastPage, page: 2, status: HttpStatusCode.TooManyRequests,
                retryAfter: TimeSpan.FromMinutes(10));
            using var paused = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(limited, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal("rate-limited", await paused.ProcessNextAsync(default));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT next_attempt_at IS NOT NULL AND isfinite(next_attempt_at)
                    AND next_attempt_at > blocked_until FROM knowledge.enrichment_request
                JOIN knowledge.enrichment_provider_cooldown ON kind = provider
                """));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT reason = 'provider-next-page' AND empty_attempts = 0 AND cardinality(sirens) = 0
                    AND jsonb_array_length(provider_pages) = 1 FROM knowledge.employer_search
                """));
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = now();
                UPDATE knowledge.enrichment_request SET next_attempt_at = now()
                """);
            using var last = new Register(nameSearchResponse: LastPage, page: 2);
            using var resumed = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(last, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal("awaiting-evidence", await resumed.ProcessNextAsync(default));
            Assert.Equal(0, await resumed.QueueEmployerNamesAsync(10, default));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT sirens = ARRAY['123456808'] AND provider_coverage = 'complete' AND empty_attempts = 0
                    AND jsonb_array_length(provider_pages) = 2 AND provider_pages->1->>'total' = '6'
                    AND provider_pages->1->>'received' = '1' AND length(provider_pages->1->>'sha256') = 64
                FROM knowledge.employer_search
                """));
            Assert.Empty(await db.QueryAsync("SELECT FROM knowledge.identity_candidate WHERE state = 'confirmed'"));
            Assert.Empty(await db.QueryAsync("SELECT FROM events.event_journal WHERE source = 'entreprises'"));
        });

    [PostgreSqlFact]
    public Task LaDisparitionDeLaDernierePageNeProuvePasUneAbsence() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(new SnapshotStore(dataSource), new IdentityProjection(dataSource), EmployerMention());
            using var first = new Register(nameSearchResponse: FirstPage);
            using var last = new Register(nameSearchResponse: """
                {"total_results":5,"total_pages":1,"page":2,"results":[]}
                """, page: 2);
            foreach (var provider in new[] { first, last })
            {
                using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                    TimeProvider.System);
                Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
                Assert.Equal("partial", await worker.ProcessNextAsync(default));
            }
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT reason = 'provider-total-changed' AND empty_attempts = 0
                    AND jsonb_array_length(provider_pages) = 2 FROM knowledge.employer_search
                """));
        });

    [PostgreSqlFact]
    public Task LaRechercheBorneeConserveUnePisteSansConclureALUnicite() =>
        WithDatabase(async (dataSource, db) =>
        {
            await Publish(new SnapshotStore(dataSource), new IdentityProjection(dataSource), EmployerMention());
            for (var page = 1; page <= 5; page++)
            {
                var response = FirstPage.Replace("\"total_results\":6", "\"total_results\":26")
                    .Replace("\"page\":1", $"\"page\":{page}");
                if (page == 1)
                    response = response.Replace("123456791", Siren);
                using var provider = new Register(nameSearchResponse: response, page: page);
                using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                    TimeProvider.System);
                Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
                Assert.Equal("partial", await worker.ProcessNextAsync(default));
                Assert.Equal(1, provider.Calls);
                if (page == 5)
                    Assert.Equal(0, await worker.QueueEmployerNamesAsync(10, default));
            }
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT reason = 'page-budget-exhausted' AND sirens = ARRAY[@Siren] AND empty_attempts = 0
                    AND jsonb_array_length(provider_pages) = 5 FROM knowledge.employer_search
                """, new { Siren }));
            Assert.Empty(await db.QueryAsync("SELECT FROM knowledge.identity_candidate WHERE state = 'confirmed'"));
        });

    [PostgreSqlFact]
    public Task LeRetraitPendantLaRechercheConserveUniquementLaFonctionEncorePublique() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var input = EmployerMention();
            var role = input.Observations.OfType<PositionObservation>().Single();
            var second = role with { Evidence = role.Evidence with { ExternalId = "second" }, Title = "Directrice" };
            await Publish(store, new IdentityProjection(dataSource),
                input with { Observations = [.. input.Observations, second] });

            LegalUnitEnrichment Start(Register register) =>
                new(dataSource, new EntrepriseConnector(register, TimeProvider.System), TimeProvider.System);

            using var first = new Register(nameSearchResponse: FirstPage);
            using var pending = Start(first);
            Assert.Equal(1, await pending.QueueEmployerNamesAsync(10, default));
            Assert.Equal("partial", await pending.ProcessNextAsync(default));
            using var secondPage = new Register(() => store.WithdrawAsync("hatvp", "observation", "role", default),
                LastPage, page: 2);
            using var interrupted = Start(secondPage);
            Assert.Equal(1, await interrupted.QueueEmployerNamesAsync(10, default));
            Assert.Equal("superseded", await interrupted.ProcessNextAsync(default));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT cardinality(sirens) = 0 AND jsonb_array_length(provider_pages) = 1 FROM knowledge.employer_search
                """));
            using var empty = new Register(nameSearchResponse: """{"total_results":0,"results":[]}""");
            using var worker = Start(empty);
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal("no-match", await worker.ProcessNextAsync(default));
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT provider_coverage = 'complete' AND empty_attempts = 1
                    AND positions = ARRAY(SELECT observation_id FROM read_model.position WHERE title = 'Directrice')
                    AND cardinality(positions) = 1 FROM knowledge.employer_search
                """));
        });

    [PostgreSqlFact]
    public Task SeulLeSuiviEnEchecDeLEditionCourantePeutReprendre() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            var registry = Attestation("lobbying");
            var first = await store.AcceptAsync(registry, default);
            var original = ObservationBatchAccepted.Create(first.BatchId!.Value, registry.Source, first.Revision);
            await projection.ProjectAsync(original, default);
            Assert.Empty(await db.QueryAsync("SELECT FROM knowledge.enrichment_request"));
            Assert.Equal(2, await db.ExecuteAsync("""
                UPDATE knowledge.registry_followup SET attempts = 3, failed_at = now() WHERE event_id = @EventId
                """, original));
            Assert.True(await RegistryFollowup.RetryAsync(dataSource, "directory", default));
            Assert.False(await RegistryFollowup.RetryAsync(dataSource, "directory", default));

            var next = await store.AcceptAsync(registry with { Document = registry.Document with { Version = "2" } }, default);
            Assert.False(await RegistryFollowup.RetryAsync(dataSource, "careers", default));
            Assert.False(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            var current = ObservationBatchAccepted.Create(next.BatchId!.Value, registry.Source, next.Revision);
            await projection.ProjectAsync(current, default);
            await projection.ProjectAsync(original, default);
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.Equal(current.EventId, await db.QuerySingleAsync<Guid>(
                "SELECT admission_event_id FROM knowledge.enrichment_request"));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.Empty(await db.QueryAsync("SELECT FROM knowledge.registry_followup"));
        });

    [PostgreSqlFact]
    public Task LeRetraitDeLaDernierePreuvePendantLaCollecteInvalideLaReponse() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var accepted = await store.AcceptAsync(Attestation("dila"), default);
            await new IdentityProjection(dataSource).ProjectAsync(
                ObservationBatchAccepted.Create(accepted.BatchId!.Value, "dila", accepted.Revision), default);
            using var provider = new Register(() => store.WithdrawAsync("dila", "observation", "service", default));
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal("superseded", await worker.ProcessNextAsync(default));
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal("withdrawn", await db.QuerySingleAsync<string>("SELECT outcome FROM knowledge.enrichment_request"));
            Assert.Empty(await db.QueryAsync("SELECT FROM events.event_journal WHERE source = 'entreprises'"));
        });

    [PostgreSqlFact]
    public Task LaNouvelleEditionRearmeLeBesoinConsulteAvantSaProjection() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            using var provider = new Register();
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            var input = Attestation("dila");
            var first = await store.AcceptAsync(input, default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(first.BatchId!.Value, "dila", first.Revision), default);
            var second = await store.AcceptAsync(input with { Document = input.Document with { Version = "2" } }, default);
            Assert.Equal("unattested", await worker.ProcessNextAsync(default));
            await projection.ProjectAsync(ObservationBatchAccepted.Create(second.BatchId!.Value, "dila", second.Revision), default);
            Assert.Equal("checked", await worker.ProcessNextAsync(default));
            Assert.Equal(1, provider.Calls);
        });

    [PostgreSqlFact]
    public Task LaLimiteDuRegistreSurvitAuRedemarrageSansBloquerLesAutresFournisseurs() =>
        WithDatabase(async (dataSource, db) =>
        {
            await db.ExecuteAsync("""
                INSERT INTO knowledge.enrichment_request (kind, request_key, input_revision, priority, next_attempt_at)
                VALUES ('entreprises', 'first', 1, 2, now()), ('entreprises', 'second', 1, 1, now()),
                       ('document', 'other', 1, 1, now());
                UPDATE knowledge.enrichment_request SET attempts = 5 WHERE request_key = 'first';
                """);
            var first = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync("entreprises", default));
            var until = DateTimeOffset.UtcNow.AddMinutes(1);
            Assert.True(await EnrichmentQueue.FinishAsync(db, null, first, "rate-limited", until, true, default));

            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT attempts = 0 AND next_attempt_at = @until FROM knowledge.enrichment_request
                WHERE kind = 'entreprises' AND request_key = 'first'
                """, new { until }));

            // Responses can outlive their lease and arrive in either order.
            var later = until.AddMinutes(1);
            Assert.False(await EnrichmentQueue.FinishAsync(db, null, first, "rate-limited", later, true, default));
            Assert.False(await EnrichmentQueue.FinishAsync(db, null, first, "rate-limited", until, true, default));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT blocked_until = @later FROM knowledge.enrichment_provider_cooldown WHERE provider = 'entreprises'
                """, new { later }));

            var restarted = new EnrichmentQueue(dataSource);
            Assert.Null(await restarted.ClaimAsync("entreprises", default));
            Assert.NotNull(await restarted.ClaimAsync("document", default));

            await db.ExecuteAsync("UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = now() WHERE provider = 'entreprises'");
            var second = Assert.IsType<EnrichmentClaim>(await restarted.ClaimAsync("entreprises", default));
            Assert.Equal("second", second.RequestKey);
        });

    [PostgreSqlFact]
    public Task LaSixiemeLimitationDuRegistreReprogrammeLaDemandeSansPerdreSaPriorite() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            await Publish(store, projection, Attestation("dila"));
            await Publish(store, projection, EmployerMention());
            var retryAfter = TimeSpan.FromHours(2);
            using var limited = new Register(status: HttpStatusCode.TooManyRequests, retryAfter: retryAfter);
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(limited, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal(1, await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET attempts = 5
                WHERE kind = 'entreprises' AND request_key = @Siren
                """, new { Siren }));
            var earliest = DateTimeOffset.UtcNow + retryAfter;
            Assert.Equal("rate-limited", await worker.ProcessNextAsync(default));
            Assert.Equal(1, limited.Calls);
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT request.outcome = 'rate-limited' AND request.lease_token IS NULL
                    AND request.next_attempt_at IS NOT NULL AND isfinite(request.next_attempt_at)
                    AND request.next_attempt_at = cooldown.blocked_until AND cooldown.blocked_until >= @earliest
                FROM knowledge.enrichment_request AS request
                JOIN knowledge.enrichment_provider_cooldown AS cooldown ON request.kind = cooldown.provider
                WHERE request.kind = 'entreprises' AND request.request_key = @Siren
                """, new { Siren, earliest }));

            using var provider = new Register();
            using var restarted = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            Assert.Null(await restarted.ProcessNextAsync(default));
            Assert.Equal(0, provider.Calls);
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_provider_cooldown SET blocked_until = now();
                UPDATE knowledge.enrichment_request SET next_attempt_at = now() WHERE request_key = @Siren
                """, new { Siren });
            Assert.Equal("checked", await restarted.ProcessNextAsync(default));
            Assert.Equal(1, provider.Calls);
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT attempts = 0 AND next_attempt_at <= now() FROM knowledge.enrichment_request
                WHERE kind = 'entreprises' AND request_key LIKE 'name:%'
                """));
        });

    [PostgreSqlFact]
    public Task LaReadmissionNeRaccourcitPasLeDelaiDuDernierBailExpire() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            await Publish(store, projection, Attestation("dila"));
            await Publish(store, projection, EmployerMention());
            using var provider = new Register();
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal(2, await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET attempts = 6, outcome = NULL, lease_token = @lease,
                    lease_expires_at = now() - interval '1 second', next_attempt_at = now() - interval '2 minutes'
                WHERE kind = 'entreprises'
                """, new { lease = Guid.NewGuid() }));

            Assert.Equal("deferred", await worker.ImportAsync(Siren, default));
            Assert.Equal(0, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal(0, provider.Calls);
            Assert.Equal(2, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.enrichment_request WHERE kind = 'entreprises'
                    AND attempts = 0 AND lease_token IS NULL AND next_attempt_at > now() AND isfinite(next_attempt_at)
                """));
        });

    [PostgreSqlFact]
    public Task LesAnciennesDemandesEpuiseesReprennentMaisPasUneIssueDefinitive() =>
        WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);
            await Publish(store, projection, Attestation("dila"));
            await Publish(store, projection, Attestation("lobbying", VerifiedHolder));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            await Publish(store, projection, EmployerMention());
            using var provider = new RneProvider();
            using var worker = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(provider, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal(3, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.enrichment_request
                WHERE kind = 'entreprises' AND admission_event_id IS NOT NULL
                """));
            // States persisted by the previous worker, including a crash on its last claim.
            await db.ExecuteAsync("""
                UPDATE knowledge.enrichment_request SET attempts = 6, next_attempt_at = NULL, outcome = 'rate-limited'
                WHERE request_key = @Siren;
                UPDATE knowledge.enrichment_request SET attempts = 6, outcome = NULL, lease_token = @lease,
                    lease_expires_at = now() - interval '30 days', next_attempt_at = now() - interval '30 days'
                WHERE request_key = @VerifiedHolder;
                UPDATE knowledge.enrichment_request SET attempts = 6, next_attempt_at = NULL, outcome = 'ambiguous'
                WHERE request_key LIKE 'name:%'
                """, new { Siren, VerifiedHolder, lease = Guid.NewGuid() });

            Assert.Equal("checked", await worker.ProcessNextAsync(default));
            Assert.Equal("checked", await worker.ProcessNextAsync(default));
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal(2, await db.QuerySingleAsync<int>("""
                SELECT count(*) FROM knowledge.enrichment_request
                WHERE kind = 'entreprises' AND outcome = 'checked' AND lease_token IS NULL
                  AND next_attempt_at > now() AND isfinite(next_attempt_at)
                """));
            Assert.True(await db.QuerySingleAsync<bool>("""
                SELECT attempts = 6 AND outcome = 'ambiguous' AND next_attempt_at IS NULL
                FROM knowledge.enrichment_request WHERE kind = 'entreprises' AND request_key LIKE 'name:%'
                """));
        });

    private static async Task Publish(SnapshotStore store, IdentityProjection projection, ObservationSnapshot edition)
    {
        var result = await store.AcceptAsync(edition, default);
        await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source,
            result.Revision), default);
    }

    private static ObservationSnapshot EmployerMention()
    {
        const string filing = "hatvp:filing:example";
        const string person = "hatvp:person:example";
        const string employer = "hatvp:organization:example";
        var doc = new ObservationDocument(filing, "1", "HATVP", "Déclaration",
            "https://example.test/hatvp/filing", "Test", DateTimeOffset.UtcNow, null, new string('c', 64));
        ObservationEvidence Evidence(string id, string locator) => new(id, locator, "declaration", null, [],
            SourceRecordId: filing);
        Observation[] observations =
        [
            new PersonObservation(Evidence(person, "/declaration/general/declarant"), person, "Camille", "Exemple"),
            new DeclarationObservation(Evidence(filing, "/declaration"), person, filing, "1", "DIA", null, null),
            new OrganizationObservation(Evidence(employer, "/declaration/activite/employeur"), employer, "Atelier",
                "declared_organization", "unknown", null, [], []),
            new PositionObservation(Evidence("role", "/declaration/activite/description"), person, employer,
                "Chargée de projet", "professional", "unknown")
        ];
        return new("hatvp", doc, observations, 1, 0, new Dictionary<string, int>());
    }

    private static ObservationSnapshot Attestation(string source, string siren = Siren, int publicationIndex = 0)
    {
        var service = source == "dila";
        var id = service ? "service" : "lobbying:org:SIREN:" + siren;
        var url = service ? "https://example.test/annuaire" : "https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json";
        var doc = new ObservationDocument(source, "1", source, source, url, "Test", DateTimeOffset.UtcNow, null,
            new string(service ? 'a' : 'b', 64));
        var entry = new OrganizationObservation(new(id, service ? "ligne 1" : $"$.publications[{publicationIndex}]",
            service ? "official_record" : "declaration", null, []), id, "Atelier",
            service ? "administrative_service" : "registered_interest_organization", "public", null, [], ["siren:" + siren])
        { IdentifierOrigin = new(service ? "dila:annuaire" : "declarant:siren:" + siren, id, true) };
        return new(source, doc, [entry], 1, 0, new Dictionary<string, int>());
    }

    private sealed class RneProvider : HttpMessageHandler, IHttpClientFactory
    {
        public string Diffusion { get; set; } = "O";
        public string Edition { get; set; } = "2025-02-01";

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false)
        {
            BaseAddress = new Uri("https://registre-national-entreprises.inpi.fr/api/")
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var body = url switch
            {
                "https://recherche-entreprises.api.gouv.fr/search?q=" + Siren => Directory(Siren, Diffusion),
                "https://recherche-entreprises.api.gouv.fr/search?q=" + VerifiedHolder => Directory(VerifiedHolder, "O"),
                "https://registre-national-entreprises.inpi.fr/api/sso/login" => """{"token":"test"}""",
                "https://registre-national-entreprises.inpi.fr/api/companies/" + Siren => $$$$"""
                    {"siren":"{{{{Siren}}}}","diffusionINSEE":"O","historique":[{"dateIntegration":"{{{{Edition}}}}"}],
                     "content":{"personneMorale":{
                       "identite":{"entreprise":{"denomination":"Société synthétique","formeJuridique":"5710"}},
                       "composition":{"pouvoirs":[
                         {"typeDePersonne":"ENTREPRISE","entreprise":{"siren":"{{{{VerifiedHolder}}}}"},
                          "roleEntreprise":"30","dateEffet":"2025-01-15"},
                         {"typeDePersonne":"ENTREPRISE","entreprise":{"siren":"{{{{UnverifiedHolder}}}}"},
                          "roleEntreprise":"30","dateEffet":"2025-01-15"}
                       ]}
                     }}}
                    """,
                _ => throw new InvalidOperationException("Requête inattendue dans le scénario RNE.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }

        private static string Directory(string siren, string diffusion) => $$"""
            {"total_results":1,"results":[{"siren":"{{siren}}","statut_diffusion":"{{diffusion}}",
                                            "nom_raison_sociale":"Atelier","nature_juridique":"5710","etat_administratif":"A"}]}
            """;
    }

    private sealed class Register(Func<Task>? beforeResponse = null, string? nameSearchResponse = null,
        int page = 1, HttpStatusCode status = HttpStatusCode.OK, TimeSpan? retryAfter = null)
        : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var query = nameSearchResponse is null ? Siren : "Atelier&per_page=5" + (page > 1 ? $"&page={page}" : "");
            Assert.Equal("https://recherche-entreprises.api.gouv.fr/search?q=" + query, request.RequestUri?.AbsoluteUri);
            Calls++;
            if (beforeResponse is not null)
                await beforeResponse();
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(nameSearchResponse ?? """
                    {"total_results":1,"results":[{"siren":"123456782","statut_diffusion":"O","nom_raison_sociale":"Atelier",
                     "nature_juridique":"5710","etat_administratif":"A"}]}
                    """)
            };
            if (retryAfter is { } delay)
                response.Headers.RetryAfter = new(delay);
            return response;
        }
    }
}
