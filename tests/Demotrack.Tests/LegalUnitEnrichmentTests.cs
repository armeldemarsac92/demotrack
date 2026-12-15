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

            async Task Publish(ObservationSnapshot edition)
            {
                var result = await store.AcceptAsync(edition, default);
                await projection.ProjectAsync(ObservationBatchAccepted.Create(result.BatchId!.Value, edition.Source,
                    result.Revision), default);
            }

            Assert.Equal("unattested", await worker.ImportAsync(Siren, default));
            await Publish(Attestation("dila"));
            await Publish(Attestation("lobbying"));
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

    private sealed class Register(Func<Task>? beforeResponse = null) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://recherche-entreprises.api.gouv.fr/search?q=" + Siren, request.RequestUri?.AbsoluteUri);
            Calls++;
            if (beforeResponse is not null)
                await beforeResponse();
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"total_results":1,"results":[{"siren":"123456782","statut_diffusion":"O","nom_raison_sociale":"Atelier",
                     "nature_juridique":"5710","etat_administratif":"A"}]}
                    """)
            };
        }
    }
}
