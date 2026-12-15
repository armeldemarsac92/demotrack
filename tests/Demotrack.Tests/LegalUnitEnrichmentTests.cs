using System.Net;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class LegalUnitEnrichmentTests
{
    private const string Siren = "123456782";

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
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));
            Assert.Equal("partial", await worker.ProcessNextAsync(default));
            Assert.Null(await worker.ProcessNextAsync(default));
            Assert.Equal(1, await worker.QueueEmployerNamesAsync(10, default));

            using var limited = new Register(nameSearchResponse: LastPage, page: 2, status: HttpStatusCode.TooManyRequests);
            using var paused = new LegalUnitEnrichment(dataSource, new EntrepriseConnector(limited, TimeProvider.System),
                TimeProvider.System);
            Assert.Equal("rate-limited", await paused.ProcessNextAsync(default));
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
                """);
            var first = Assert.IsType<EnrichmentClaim>(await new EnrichmentQueue(dataSource).ClaimAsync("entreprises", default));
            var until = DateTimeOffset.UtcNow.AddMinutes(1);
            Assert.True(await EnrichmentQueue.FinishAsync(db, null, first, "rate-limited", until, true, default));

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

    private static ObservationSnapshot Attestation(string source)
    {
        var service = source == "dila";
        var id = service ? "service" : "lobbying:org:SIREN:" + Siren;
        var url = service ? "https://example.test/annuaire" : "https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json";
        var doc = new ObservationDocument(source, "1", source, source, url, "Test", DateTimeOffset.UtcNow, null,
            new string(service ? 'a' : 'b', 64));
        var entry = new OrganizationObservation(new(id, service ? "ligne 1" : "$.publications[0]",
            service ? "official_record" : "declaration", null, []), id, "Atelier",
            service ? "administrative_service" : "registered_interest_organization", "public", null, [], ["siren:" + Siren]);
        return new(source, doc, [entry], 1, 0, new Dictionary<string, int>());
    }

    private sealed class Register(Func<Task>? beforeResponse = null, string? nameSearchResponse = null,
        int page = 1, HttpStatusCode status = HttpStatusCode.OK)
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
            return new(status)
            {
                Content = new StringContent(nameSearchResponse ?? """
                    {"total_results":1,"results":[{"siren":"123456782","statut_diffusion":"O","nom_raison_sociale":"Atelier",
                     "nature_juridique":"5710","etat_administratif":"A"}]}
                    """)
            };
        }
    }
}
