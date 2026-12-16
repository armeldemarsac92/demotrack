using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class LegalUnitTests
{
    [PostgreSqlFact]
    public Task UneInscriptionNeConfirmePasUneIdentiteEtLesDeuxSuiventLeursPreuves() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string siren = "123456782";
            const string other = "987654324";
            const string registrant = "lobbying:org:SIREN:" + siren;
            var store = new SnapshotStore(dataSource);
            var projection = new IdentityProjection(dataSource);

            OrganizationObservation Service(params string[] references) => new(
                new("service", "ligne 1", "official_record", null, []), "service", "Bureau",
                "administrative_service", "public", null, [], references);

            async Task<Guid> Publish(string source, int day, string url, OrganizationObservation entry, string scope = "", params Observation[] additional)
            {
                var document = new ObservationDocument(source, $"v{day}", "Test", "Annuaire", url, "Test",
                    DateTimeOffset.UtcNow, new DateOnly(2026, 1, day), new string((char)('a' + day), 64));
                await using var tx = await db.BeginTransactionAsync();
                var edition = await SnapshotStore.AcceptAsync(db, tx,
                    new(source, document, [entry, .. additional], 1 + additional.Length, 0, new Dictionary<string, int>()),
                    scope, null, default);
                var batch = edition.BatchId!.Value;
                if (scope.Length > 0)
                    await db.ExecuteAsync("""
                        INSERT INTO ingestion.legal_unit_observation (batch_id, siren, outcome, legal_form, administrative_state)
                        VALUES (@batch, @scope, 'checked', '7210', 'A')
                        """, new { batch, scope }, tx);
                await tx.CommitAsync();
                await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, source, edition.Revision), default);
                return await db.QuerySingleAsync<Guid>(
                    "SELECT entity_id FROM read_model.projected_identity WHERE source = @source AND revision = @Revision AND kind = 'organization'",
                    new { source, edition.Revision });
            }

            Task<Guid> Directory(int day, params string[] references) =>
                Publish("dila", day, "https://example.test/annuaire", Service(references), "",
                    new PersonObservation(new("person", "ligne 2", "official_record", null, []), "p", "Alex", "Exemple"),
                    new PositionObservation(new("role", "ligne 3", "official_record", null, []),
                        "p", "service", "Direction", "administrative_assignment", "observed_current"));
            Task<Guid> Register(int day, string key)
            {
                var id = $"entreprises:siren:{key}";
                return Publish("entreprises", day, $"https://recherche-entreprises.api.gouv.fr/search?q={key}",
                    new(new(id, "$.results[0]", "official_record", null, []), id,
                        "Atelier", "legal_unit", "unknown", null, [], [$"siren:{key}"], null, SirenEvidence.Register), key);
            }

            var service = await Directory(1, $"siren:{siren}");
            const string client = registrant + ":client:SIREN:" + other;
            var alias = await Publish("lobbying", 1, "https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json",
                new(new(registrant, "$.publications[0]", "declaration", null, [], SourceRecordId: registrant), registrant,
                    "Atelier déclaré", "registered_interest_organization", "unknown", null, [], [$"siren:{siren}"]), "",
                new LobbyingClientObservation(new(client, "$.publications[0].clients[0]", "declaration", null, [],
                    SourceRecordId: client), registrant, "SIREN", other, "Mandant", null, null, null, null));
            async Task<int> ActiveRegisters(string key) => await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.reconciliation_candidates('public', 'organization',
                    ARRAY[ROW('register', 'siren:' || @key)::knowledge.reconciliation_block_key])
                """, new { key });

            var unit = await Register(1, siren);
            Assert.Equal(1, await ActiveRegisters(siren));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            static string Path(Guid id) => $"/api/canonical/entities/{id}/legal-unit";

            var search = $"/api/canonical/search?source=entreprises&q={siren}";
            var hit = Assert.Single((await http.GetFromJsonAsync<JsonElement>(search)).GetProperty("items").EnumerateArray());
            Assert.Equal(alias, hit.GetProperty("id").GetGuid());
            Assert.Equal("entreprises", hit.GetProperty("matchedFacts")[0].GetProperty("source").GetString());

            const string direct = "/api/canonical/legal-units/";
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(direct + "123456781")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(direct + other)).StatusCode);
            var record = await http.GetFromJsonAsync<JsonElement>(direct + siren);
            Assert.Equal("public", record.GetProperty("sector").GetString());
            var registered = await http.GetFromJsonAsync<JsonElement>(Path(service));
            Assert.Equal(record.GetRawText(), registered.GetProperty("legalUnit").GetRawText());
            Assert.Equal(unit, registered.GetProperty("legalUnit").GetProperty("entityId").GetGuid());
            Assert.Equal(service, registered.GetProperty("identifierProof").GetProperty("organizationId").GetGuid());
            Assert.Equal("registration", registered.GetProperty("identifierProof").GetProperty("relation").GetString());
            var neighbors = $"/api/canonical/graph/{service}/neighbors?relationshipType=REGISTERED_UNDER";
            var page = await http.GetFromJsonAsync<JsonElement>(neighbors);
            var edge = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(service, edge.GetProperty("from").GetProperty("id").GetGuid());
            Assert.Equal(alias, edge.GetProperty("to").GetProperty("id").GetGuid());
            var reverse = $"/api/canonical/graph/{alias}/neighbors?relationshipType=REGISTERED_UNDER";
            var evidence = $"/api/canonical/graph/edges/{edge.GetProperty("edgeId").GetInt64()}/evidence?rootId={alias}";
            Assert.Single((await http.GetFromJsonAsync<JsonElement>(reverse)).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(evidence)).StatusCode);

            // The mapping stays confirmed. Only the publication contract changes.
            await db.ExecuteAsync($"""
                ALTER VIEW read_model.published_identity RENAME TO original_publication;
                CREATE VIEW read_model.published_identity AS
                SELECT * FROM read_model.original_publication WHERE entity_id <> '{alias}';
                """);
            var fallback = await http.GetFromJsonAsync<JsonElement>(neighbors);
            Assert.Equal(unit, Assert.Single(fallback.GetProperty("items").EnumerateArray())
                .GetProperty("to").GetProperty("id").GetGuid());

            await db.ExecuteAsync($"""
                CREATE OR REPLACE VIEW read_model.published_identity AS
                SELECT * FROM read_model.original_publication WHERE entity_id <> '{unit}';
                """);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(neighbors)).GetProperty("items").EnumerateArray());
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(reverse)).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(evidence)).StatusCode);
            await db.ExecuteAsync("""
                DROP VIEW read_model.published_identity;
                ALTER VIEW read_model.original_publication RENAME TO published_identity;
                """);

            // The same registry event also re-examines the declarant's identity.
            var confirmed = await http.GetFromJsonAsync<JsonElement>(Path(alias));
            var identifier = confirmed.GetProperty("identifierProof");
            Assert.Equal("identity", identifier.GetProperty("relation").GetString());
            var aliasProof = "/api/canonical/sources/" + identifier.GetProperty("sourceReference").GetString();
            var registerProof = "/api/canonical/sources/" + registered.GetProperty("legalUnit")
                .GetProperty("proof").GetProperty("sourceReference").GetString();
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(aliasProof)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(registerProof)).StatusCode);

            var career = $"/api/organizations/{alias}/career";
            var linked = Assert.Single((await http.GetFromJsonAsync<JsonElement>(career)).GetProperty("items").EnumerateArray());
            Assert.Equal(service, linked.GetProperty("organization").GetProperty("id").GetGuid());
            Assert.Equal(3, linked.GetProperty("legalIdentity").GetProperty("sources").GetArrayLength());

            await Directory(2, $"siren:{other}");
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(career)).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(service))).StatusCode);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_registration"));
            await Publish("contested", 1, "https://example.test/registre",
                new(new("other", "ligne 1", "official_record", null, []), "other",
                    "Autre unité", "legal_unit", "unknown", null, [], [$"siren:{other}"], null, SirenEvidence.Register));
            var nextUnit = await Register(2, other);
            Assert.Equal(2, await ActiveRegisters(other));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(direct + other)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(service))).StatusCode);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.organization_registration"));
            var clients = $"/api/canonical/entities/{alias}/lobbying?view=clients";
            async Task<JsonElement> Client() =>
                Assert.Single((await http.GetFromJsonAsync<JsonElement>(clients)).GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, (await Client()).GetProperty("clientOrganizationId").ValueKind);
            var conflict = await http.GetFromJsonAsync<JsonElement>(neighbors);
            Assert.Empty(conflict.GetProperty("items").EnumerateArray());
            await store.WithdrawAsync("contested", "observation", "other", default);
            Assert.Equal(1, await ActiveRegisters(other));
            Assert.Equal(nextUnit, (await Client()).GetProperty("clientOrganizationId").GetGuid());
            var corrected = await http.GetFromJsonAsync<JsonElement>(Path(service));
            Assert.Equal(nextUnit, corrected.GetProperty("legalUnit").GetProperty("entityId").GetGuid());
            var updated = await http.GetFromJsonAsync<JsonElement>(neighbors);
            var newEdge = Assert.Single(updated.GetProperty("items").EnumerateArray());
            Assert.Equal(nextUnit, newEdge.GetProperty("to").GetProperty("id").GetGuid());
            await Directory(3, $"siren:{siren}", $"siret:{other}00010");
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(service))).StatusCode);
            await Directory(4, $"siren:{siren}");
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(Path(service))).StatusCode);

            await db.ExecuteAsync("""
                INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
                SELECT observation_id, 'document', 'notice' FROM read_model.projected_identity WHERE entity_id = @alias
                """, new { alias });
            await store.WithdrawAsync("lobbying", "document", "notice", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(aliasProof)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(registerProof)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/canonical/entities/{unit}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(alias))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(Path(service))).StatusCode);
            await store.WithdrawAsync("dila", "observation", "service", default);
            await projection.RebuildAsync("dila", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(service))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(unit))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(direct + siren)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(registerProof)).StatusCode);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>(search)).GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/entities/{unit}")).StatusCode);
        });
}
