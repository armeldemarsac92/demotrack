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
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed partial class LegalUnitTests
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
                "administrative_service", "public", null, [], references)
            { IdentifierOrigin = new("dila:annuaire", "service", true) };

            Task<Guid> Publish(string source, int day, string url, OrganizationObservation entry, string scope = "", params Observation[] additional) =>
                PublishAsync(db, projection, source, Document(source, day, url), entry, scope, additional);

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
                        "Atelier", "legal_unit", "unknown", null, [], [$"siren:{key}"], null, SirenEvidence.Register)
                    { IdentifierOrigin = new("insee:sirene", key, true) }, key);
            }

            var service = await Directory(1, $"siren:{siren}");
            const string client = registrant + ":client:SIREN:" + other;
            var alias = await Publish("lobbying", 1, "https://www.hatvp.fr/agora/opendata/agora_repertoire_opendata.json",
                new(new(registrant, "$.publications[0]", "declaration", null, [], SourceRecordId: registrant), registrant,
                    "Atelier déclaré", "registered_interest_organization", "unknown", null, [], [$"siren:{siren}"])
                { IdentifierOrigin = new("declarant:siren:" + siren, registrant, true) }, "",
                new LobbyingClientObservation(new(client, "$.publications[0].clients[0]", "declaration", null, [],
                    SourceRecordId: client), registrant, "SIREN", other, "Mandant", null, null, null, null)
                { IdentifierOrigin = new("declarant:siren:" + siren, client, true) });
            // Count the inputs considered by LegalUnitRegistry before it decides what may be published.
            async Task<int> ActiveRegisters(string key) => await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM knowledge.organization_siren
                WHERE siren = @key AND purpose IN ('register', 'candidate')
                """, new { key });

            var unit = await Register(1, siren);
            Assert.Equal(1, await ActiveRegisters(siren));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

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
            var competitor = await Publish("contested", 1, "https://example.test/registre",
                new(new("other", "ligne 1", "official_record", null, []), "other",
                    "Autre unité", "legal_unit", "unknown", null, [], [$"siren:{other}"], null, SirenEvidence.Register)
                { IdentifierOrigin = new("contested:register", "other", true) });
            var nextUnit = await Register(2, other);
            Assert.Equal(2, await ActiveRegisters(other));
            // Municipal and corporate mandates also use this public register view.
            const string eligible = "SELECT count(*) FROM read_model.verified_legal_unit_registration WHERE siren = @other";
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(eligible, new { other }));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/canonical/entities/{competitor}")).StatusCode);
            Assert.Empty((await http.GetFromJsonAsync<JsonElement>($"/api/canonical/search?source=contested&q={other}"))
                .GetProperty("items").EnumerateArray());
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
            Assert.Equal(1, await db.ExecuteScalarAsync<int>(eligible, new { other }));
            Assert.Equal(nextUnit, (await Client()).GetProperty("clientOrganizationId").GetGuid());
            var corrected = await http.GetFromJsonAsync<JsonElement>(Path(service));
            Assert.Equal(nextUnit, corrected.GetProperty("legalUnit").GetProperty("entityId").GetGuid());
            var updated = await http.GetFromJsonAsync<JsonElement>(neighbors);
            var newEdge = Assert.Single(updated.GetProperty("items").EnumerateArray());
            Assert.Equal(nextUnit, newEdge.GetProperty("to").GetProperty("id").GetGuid());
            await Directory(3, $"siren:{siren}", $"siret:{other}00019");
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

    [PostgreSqlFact]
    public Task LaCommunePerdSonSeulAppuiQuandLeMandatDisparaitDeLaDeclarationCourante() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string siren = "123456782";
            const string code = "75001";
            var projection = new IdentityProjection(dataSource);
            ObservationEvidence Evidence(string key, string path) =>
                new(key, "/declaration" + path, "declaration", null, [], SourceRecordId: "declaration");
            var commune = new OrganizationObservation(Evidence("commune", "/general/organe/labelOrgane"),
                "commune", "Commune témoin", "declared_municipality", "public", null, [], []);
            var holder = new PersonObservation(Evidence("declarant", "/general/declarant"), "person", "Alex", "Exemple");
            var declaration = new DeclarationObservation(Evidence("declaration", ""), "person", "1", "1", "DI", "2026-01-02", "day");
            var role = new PositionObservation(Evidence("mandat", "/general/qualiteDeclarant"), "person", "commune",
                "Maire", "public_mandate", "unknown", new DateOnly(2026, 1, 1), EffectiveFromPrecision: "day",
                MunicipalityCode: code, MunicipalityCodeLocator: "/declaration/general/organe/codeOrgane");
            ObservationDocument Edition(int day) => Document("hatvp", day, Demotrack.Ingestion.HatvpConnector.ExportUrl);
            await PublishAsync(db, projection, "hatvp", Edition(1), commune, "", holder, declaration, role);
            var position = await db.QuerySingleAsync<long>("SELECT position_observation_id FROM ingestion.current_hatvp_municipal_mandate");

            // Supply the three independent documentary checks for the only mandate.
            await db.ExecuteAsync("""
                INSERT INTO ingestion.hatvp_municipal_code_check (municipality_code, checked_at, siren, name_key)
                VALUES (@code, now(), @siren, 'commune');
                INSERT INTO ingestion.hatvp_municipal_check (position_observation_id, checked_at, siren, name_key)
                VALUES (@position, now(), @siren, 'commune');
                WITH pieces AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    SELECT 'hatvp-municipal-registry', label, label, 'Test', label, 'https://commune.test/' || label,
                           'Test', now(), repeat(letter, 64)
                    FROM (VALUES ('municipal-archive', 'a'), ('municipal-geography', 'b'), ('municipal-current', 'c')) t(label, letter)
                    RETURNING id, external_id
                )
                INSERT INTO ingestion.hatvp_municipal_reference (position_observation_id, nature, document_id, locator, observed_at)
                SELECT @position, external_id, id, 'ligne 1', now() FROM pieces
                """, new { code, siren, position });
            var unit = await PublishAsync(db, projection, "registre", Document("registre", 1, "https://registre.test"),
                new(new("folio", "ligne 1", "official_record", null, []), "unite", "Commune témoin",
                    "legal_unit", "public", null, [], [$"siren:{siren}"], SirenEvidence: SirenEvidence.Register)
                { IdentifierOrigin = new("autorite", "folio", true) }, siren);
            const string visible = "SELECT EXISTS (SELECT FROM read_model.published_identity WHERE entity_id = @unit)";
            Assert.True(await db.ExecuteScalarAsync<bool>(visible, new { unit }));

            await PublishAsync(db, projection, "hatvp", Edition(2), commune, "", holder, declaration);
            Assert.True(await db.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT FROM ingestion.public_observation WHERE id = @position)",
                new { position }));
            Assert.False(await db.ExecuteScalarAsync<bool>(visible, new { unit }));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.legal_unit_support"));
        });

    [PostgreSqlFact]
    public Task LaRestrictionDUnAutreRegistrePrendEffetAvantLaProjection() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string siren = "123456782";
            var projection = new IdentityProjection(dataSource);
            var service = new OrganizationObservation(
                new("bureau", "ligne 1", "official_record", null, []), "bureau", "Bureau",
                "administrative_service", "public", null, [], [$"siren:{siren}"])
            { IdentifierOrigin = new("annuaire", "bureau", true) };
            var register = new OrganizationObservation(
                new("unite", "folio 1", "official_record", null, []), "unite", "Commune",
                "legal_unit", "public", null, [], [$"siren:{siren}"], SirenEvidence: SirenEvidence.Register)
            { IdentifierOrigin = new("registre", "unite", true) };
            var id = await PublishAsync(db, projection, "annuaire", Document("annuaire", 1, "https://annuaire.test"), service);
            var unit = await PublishAsync(db, projection, "communes", Document("communes", 1, "https://communes.test"), register, siren);

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var response = await http.GetFromJsonAsync<JsonElement>(Path(id));
            var proof = "/api/canonical/sources/" + response.GetProperty("legalUnit")
                .GetProperty("proof").GetProperty("sourceReference").GetString();

            const string source = "publication-rights";
            var veto = new OrganizationObservation(
                new("avis", "ligne 1", "official_record", null, [], IsPublic: false),
                "avis", "Diffusion restreinte", "unknown", "unknown", null, [], []);
            var snapshot = new ObservationSnapshot(source, Document(source, 1, "https://registre.test"), [veto], 1, 0,
                new Dictionary<string, int>())
            { RegisterCheck = new(siren, "restricted") };
            await using var tx = await db.BeginTransactionAsync();
            var admission = await SnapshotStore.AcceptAsync(db, tx, snapshot, siren, null, default);
            await tx.CommitAsync();

            foreach (var route in new[] { Path(id), $"/api/canonical/entities/{unit}", proof })
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(route)).StatusCode);

            await projection.ProjectAsync(ObservationBatchAccepted.Create(admission.BatchId!.Value, source, admission.Revision), default);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.legal_unit_selection"));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge.organization_registration"));

            // A second positive check lifts the veto but introduces competition.
            var replacement = await PublishAsync(db, projection, source, Document(source, 2, "https://registre.test"),
                register with { IdentifierOrigin = new(source, "unite", true) }, siren);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(id))).StatusCode);
            await new SnapshotStore(dataSource).WithdrawAsync("communes", "observation", "unite", default);
            var restored = await http.GetFromJsonAsync<JsonElement>(Path(id));
            Assert.Equal(replacement, restored.GetProperty("legalUnit").GetProperty("entityId").GetGuid());
        });

    [PostgreSqlFact]
    public Task DesAttestationsIndependantesRetrouventUneUniteApresLesDeclarations() =>
        CorrespondanceIndependanteDuProducteur(registerFirst: false);

    [PostgreSqlFact]
    public Task DesAttestationsIndependantesRetrouventUneUniteDejaInscrite() =>
        CorrespondanceIndependanteDuProducteur(registerFirst: true);

    private static Task CorrespondanceIndependanteDuProducteur(bool registerFirst) =>
        WithDatabase(async (dataSource, db) =>
        {
            const string siren = "123456782";
            var projection = new IdentityProjection(dataSource);
            var register = new OrganizationObservation(
                new("folio-49", "registre, folio 49", "official_record", null, []), "notice-71",
                "Institut communal", "legal_unit", "public", null, [], [$"siren:{siren}"], SirenEvidence: SirenEvidence.Register)
            { IdentifierOrigin = new("registre:communal", "folio-49", true) };
            var western = new OrganizationObservation(
                new("line-87", "colonne B, ligne 87", "official_record", null, []), "antenne-ouest",
                "Antenne ouest", "administrative_service", "public", null, [], [$"siren:{siren}", $"siret:{siren}00002"])
            { IdentifierOrigin = new("annuaire:ouest", "line-87", true) };
            var eastern = new OrganizationObservation(
                new("note-3", "annexe C, entrée 3", "official_record", null, []), "antenne-est",
                "Antenne est", "administrative_service", "public", null, [], [$"siren:{siren}", $"siret:{siren}00010"])
            { IdentifierOrigin = new("annuaire:est", "note-3", true) };
            var declarant = new OrganizationObservation(
                new("form-92", "formulaire 92, rubrique 1", "declaration", null, []), "decl-52",
                "Institut déclaré", "registered_interest_organization", "unknown", null, [], [$"siren:{siren}"])
            { IdentifierOrigin = new("declaration:52", "form-92", true) };
            var secondDeclarant = new OrganizationObservation(
                new("entry-q", "onglet déclarants, ligne Q", "declaration", null, []), "decl-x",
                "Institut représentant", "registered_interest_organization", "unknown", null, [], [$"siren:{siren}"])
            { IdentifierOrigin = new("declaration:x", "entry-q", true) };

            static ObservationDocument Piece(string source, int day) =>
                Document(source, day, $"https://{source}.example.test/export/{day}") with { Producer = "Éditeur commun" };
            Task<Guid> Publish(string source, int day, OrganizationObservation entry, string scope = "") =>
                PublishAsync(db, projection, source, Piece(source, day), entry, scope);
            Task<Guid> Register() => Publish("civil-register", 1, register, siren);

            var earlyUnit = registerFirst ? await Register() : (Guid?)null;
            var firstService = await Publish("west-directory", 1, western);
            var secondService = await Publish("east-directory", 1, eastern);
            var firstAlias = await Publish("interests-register", 1, declarant);
            var secondAlias = await Publish("public-declarations", 1, secondDeclarant);
            var copied = await Publish("registry-copy", 1, declarant with
            {
                DisplayName = "Autre nom reproduit",
                IdentifierOrigin = register.IdentifierOrigin! with { IsOriginal = false }
            });
            var unknown = await Publish("unattested-directory", 1, western with { IdentifierOrigin = null });

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            if (!registerFirst)
            {
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(firstService))).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(firstAlias))).StatusCode);
            }
            var unit = earlyUnit ?? await Register();

            async Task AssertProof(JsonElement proof, string source, int day, OrganizationObservation entry)
            {
                var piece = Piece(source, day);
                Assert.Equal(source, proof.GetProperty("source").GetString());
                Assert.Equal(entry.Evidence.ExternalId, proof.GetProperty("observationKey").GetString());
                Assert.Equal(piece.Producer, proof.GetProperty("producer").GetString());
                Assert.Equal(piece.Url, proof.GetProperty("documentUrl").GetString());
                Assert.Equal(piece.Sha256, proof.GetProperty("documentSha256").GetString());
                Assert.Equal(entry.Evidence.Locator, proof.GetProperty("locator").GetString());
                await AssertPublishedProofAsync(http, proof.GetProperty("sourceReference").GetString(),
                    piece.Sha256, entry.Evidence.Locator);
            }

            var registered = (await http.GetFromJsonAsync<JsonElement>(Path(unit))).GetProperty("legalUnit");
            Assert.Equal(unit, registered.GetProperty("entityId").GetGuid());
            Assert.Equal(siren, registered.GetProperty("siren").GetString());
            await AssertProof(registered.GetProperty("proof"), "civil-register", 1, register);

            async Task AssertMatch(Guid id, string source, int day, OrganizationObservation entry, string relation)
            {
                var result = await http.GetFromJsonAsync<JsonElement>(Path(id));
                Assert.Equal(registered.GetRawText(), result.GetProperty("legalUnit").GetRawText());
                var proof = result.GetProperty("identifierProof");
                Assert.Equal(id, proof.GetProperty("organizationId").GetGuid());
                Assert.Equal(relation, proof.GetProperty("relation").GetString());
                Assert.Equal(entry.RegistryIdentifiers, proof.GetProperty("registryIdentifiers").EnumerateArray()
                    .Select(x => x.GetString()).ToArray());
                await AssertProof(proof, source, day, entry);
            }

            async Task<Guid[]> Ids(string url)
            {
                var response = await http.GetFromJsonAsync<JsonElement>("/api/canonical/" + url);
                return response.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
            }

            const string directory = "directory?kind=organization&view=canonical";
            const string byAlias = "entities?kind=organization&name=Institut%20repr";
            Assert.Equal(new[] { unit, firstService, secondService, copied, unknown }.Order(), (await Ids(directory)).Order());
            Assert.Equal(unit, Assert.Single(await Ids(byAlias)));
            Assert.Equal(unit, Assert.Single(await Ids("search?kind=organization&q=institut")));
            Assert.Equal(unit, (await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{secondAlias}")).GetProperty("id").GetGuid());

            Assert.NotEqual(firstService, secondService);
            foreach (var id in new[] { firstService, secondService })
                Assert.Equal(id, (await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}")).GetProperty("id").GetGuid());
            await AssertMatch(firstService, "west-directory", 1, western, "registration");
            await AssertMatch(secondService, "east-directory", 1, eastern, "registration");
            await AssertMatch(firstAlias, "interests-register", 1, declarant, "identity");
            await AssertMatch(secondAlias, "public-declarations", 1, secondDeclarant, "identity");
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(copied))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(unknown))).StatusCode);

            await Publish("west-directory", 2, western with { RegistryIdentifiers = [$"siren:{siren}", "siret:98765432400019"] });
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(firstService))).StatusCode);
            await AssertMatch(secondService, "east-directory", 1, eastern, "registration");
            var renamed = western with { DisplayName = "Nouvelle antenne ouest" };
            Assert.Equal(firstService, await Publish("west-directory", 3, renamed));
            await AssertMatch(firstService, "west-directory", 3, renamed, "registration");

            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("interests-register", "observation", declarant.Evidence.ExternalId, default);
            await projection.RebuildAsync("interests-register", default);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(firstAlias))).StatusCode);
            await AssertMatch(secondAlias, "public-declarations", 1, secondDeclarant, "identity");
            Assert.Equal(secondAlias, Assert.Single(await Ids(byAlias)));
            Assert.Equal(new[] { secondAlias, firstService, secondService, copied, unknown }.Order(), (await Ids(directory)).Order());

            await store.WithdrawAsync("civil-register", "document", Piece("civil-register", 1).ExternalId, default);
            Assert.Empty(await Ids("search?kind=organization&source=civil-register&q=institut"));
            await projection.RebuildAsync("civil-register", default);
            foreach (var id in new[] { firstService, secondService, secondAlias, unit })
                Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(Path(id))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/canonical/sources/" +
                registered.GetProperty("proof").GetProperty("sourceReference").GetString())).StatusCode);
        });

    [PostgreSqlFact]
    public Task DeuxRegistresGardentLeursTravauxEtLeursPreuvesDeClient() =>
        WithDatabase(async (dataSource, db) =>
        {
            const string siren = "987654324";
            const string correctedSiren = "123456782";
            var projection = new IdentityProjection(dataSource);
            Task<Guid> Register(string number, string key, int day, string folio) =>
                PublishAsync(db, projection, "office", Document("registre", day, $"https://example.test/{key}"),
                    new(new(folio, folio, "official_record", null, []), key, "Mandant", "legal_unit",
                        "unknown", null, [], [$"siren:{number}"], SirenEvidence: SirenEvidence.Register)
                    { IdentifierOrigin = new("autorite:registre", folio, true) }, number);
            var unit = await Register(siren, "unite", 1, "folio");
            Task<Guid> Declare(string publisher, string locator, int day, string number) =>
                PublishAsync(db, projection, publisher, Document(publisher, day, $"https://example.test/{publisher}"),
                    new(new("fiche", locator, "declaration", null, []), "titulaire", publisher,
                        "registered_interest_organization", "unknown", null, [], []), "",
                    new LobbyingClientObservation(new("annexe", locator + " B", "declaration", null, []),
                        "titulaire", "SIREN", number, "Mandant", null, null, null, null)
                    { IdentifierOrigin = new("declaration:" + publisher, "annexe", true) });
            var first = await Declare("bulletin", "page 7", 1, siren);
            var second = await Declare("tableau", "ligne 12", 1, siren);

            Assert.Equal(2, await db.ExecuteAsync("""
                UPDATE knowledge.registry_followup SET attempts = 3, failed_at = now() WHERE kind = 'directory'
                """));
            Assert.True(await RegistryFollowup.RetryAsync(dataSource, "directory", default));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("""
                SELECT count(DISTINCT edge.source) FROM read_model.lobbying_client_relation relation
                JOIN knowledge.graph_edge_key edge USING (edge_id)
                JOIN read_model.projected_identity registrant ON registrant.entity_id = relation.registrant_id
                WHERE relation.legal_unit_id = @unit AND edge.source = registrant.source
                """, new { unit }));

            await using var app = await StartApiAsync(dataSource);
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            async Task<JsonElement.ArrayEnumerator> Clients(Guid id) =>
                (await http.GetFromJsonAsync<JsonElement>($"/api/canonical/entities/{id}/lobbying?view=clients"))
                .GetProperty("items").EnumerateArray();
            async Task<JsonElement> Client(Guid id) => Assert.Single(await Clients(id));
            Task<(long EdgeId, long Observation)> FirstRelation() => db.QuerySingleAsync<(long, long)>("""
                SELECT edge_id, client_observation_id FROM knowledge.lobbying_client_relation WHERE registrant_id = @first
                """, new { first });
            Assert.Equal(unit, (await Client(first)).GetProperty("clientOrganizationId").GetGuid());
            var original = await FirstRelation();

            // The producer keeps the proof key, but corrects the named client before the next registry follow-up.
            Assert.Equal(first, await Declare("bulletin", "page 7", 2, correctedSiren));
            var correctedUnit = await Register(correctedSiren, "unite-corrigee", 2, "folio-corrige");
            Assert.Equal(correctedUnit, (await Client(first)).GetProperty("clientOrganizationId").GetGuid());
            Assert.Equal(unit, (await Client(second)).GetProperty("clientOrganizationId").GetGuid());
            var corrected = await FirstRelation();
            Assert.Equal(original.EdgeId, corrected.EdgeId);
            Assert.NotEqual(original.Observation, corrected.Observation);
            Assert.Equal(siren, await db.QuerySingleAsync<string>("""
                SELECT siren FROM ingestion.lobbying_client_siren_claim WHERE observation_id = @Observation
                """, new { original.Observation }));

            var evidencePath = $"/api/canonical/graph/edges/{original.EdgeId}/evidence?rootId={first}";
            var evidence = await http.GetFromJsonAsync<JsonElement>(evidencePath);
            Assert.Equal(2, evidence.GetProperty("proof").GetProperty("revision").GetInt64());
            Assert.Equal("annexe", evidence.GetProperty("proof").GetProperty("observationKey").GetString());
            Assert.Equal("folio-corrige", Assert.Single(evidence.GetProperty("corroboratingProofs").EnumerateArray())
                .GetProperty("proof").GetProperty("observationKey").GetString());
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.True(await RegistryFollowup.RunNextAsync(dataSource, NullLogger.Instance, default));
            Assert.Equal(corrected, await FirstRelation());

            var store = new SnapshotStore(dataSource);
            await store.WithdrawAsync("office", "observation", "folio-corrige", default);
            Assert.Equal(JsonValueKind.Null, (await Client(first)).GetProperty("clientOrganizationId").ValueKind);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(evidencePath)).StatusCode);
            Assert.Equal(unit, (await Client(second)).GetProperty("clientOrganizationId").GetGuid());
            Assert.Equal(correctedUnit, await Register(correctedSiren, "unite-corrigee", 3, "folio-repris"));
            Assert.Equal(correctedUnit, (await Client(first)).GetProperty("clientOrganizationId").GetGuid());
            Assert.Equal(corrected, await FirstRelation());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(evidencePath)).StatusCode);

            await store.WithdrawAsync("bulletin", "observation", "annexe", default);
            await projection.RebuildAsync("bulletin", default);
            Assert.Empty(await Clients(first));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(evidencePath)).StatusCode);
            Assert.Equal(unit, (await Client(second)).GetProperty("clientOrganizationId").GetGuid());
        });

    private static string Path(Guid id) => $"/api/canonical/entities/{id}/legal-unit";

    private static ObservationDocument Document(string source, int day, string url) =>
        new(source, $"v{day}", $"Producteur {source}", "Annuaire", url, "Test",
            DateTimeOffset.UtcNow, new DateOnly(2026, 1, day),
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{source}:{day}"))));

    private static async Task<Guid> PublishAsync(NpgsqlConnection db, IdentityProjection projection, string source,
        ObservationDocument document, OrganizationObservation entry, string scope = "", params Observation[] additional)
    {
        await using var tx = await db.BeginTransactionAsync();
        var snapshot = new ObservationSnapshot(source, document, [entry, .. additional],
            1 + additional.Length, 0, new Dictionary<string, int>())
        {
            RegisterCheck = scope.Length > 0 ? new(scope, "checked", "7210", AdministrativeState: "A", CreatedOn: new DateOnly(1990, 1, 1)) : null
        };
        var edition = await SnapshotStore.AcceptAsync(db, tx, snapshot, scope, null, default);
        var batch = edition.BatchId!.Value;
        await tx.CommitAsync();
        await projection.ProjectAsync(ObservationBatchAccepted.Create(batch, source, edition.Revision), default);
        return await db.QuerySingleAsync<Guid>(
            "SELECT entity_id FROM read_model.projected_identity WHERE source = @source AND revision = @Revision AND kind = 'organization'",
            new { source, edition.Revision });
    }
}
