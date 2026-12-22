using System.Net;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class LobbyingPeopleObservationsTests
{
    [Theory]
    [InlineData(", \"nomUsage\": \"  Collectif Démo  \"", "  Collectif Démo  ")]
    [InlineData(", \"nomUsage\": \"\"", null)]
    [InlineData(", \"nomUsage\": null", null)]
    [InlineData("", null)]
    public async Task MapsTheUsageNameSeparatelyFromTheRegistrationName(string field, string? expected)
    {
        var export = $$"""
            {"publications": [
                {"typeIdentifiantNational": "SIREN", "identifiantNational": "123456782",
                 "denomination": "Organisation Démo"{{field}}}
            ]}
            """;

        var snapshot = await ReadAsync(export);

        Assert.EndsWith(":lobbying-facts-v7", snapshot.Document.Version);
        var organization = Assert.IsType<OrganizationObservation>(Assert.Single(snapshot.Observations));
        Assert.Equal(expected, organization.UsageName);
        Assert.Equal("Organisation Démo", organization.DisplayName);
        Assert.Equal("lobbying:org:SIREN:123456782", organization.SourceEntityId);
        Assert.Equal("siren:123456782", Assert.Single(organization.RegistryIdentifiers));
        Assert.Empty(organization.FormerNames);
    }

    [Fact]
    public async Task MapsActivitiesActionsClientsAndRolesAsOneRegisterEdition()
    {
        const string export = """
            {"publications": [{
                "typeIdentifiantNational": "SIREN",
                "identifiantNational": "123456789",
                "denomination": "Organisation Démo",
                "categorieOrganisation": {"label": "Association"},
                "lienSiteWeb": "https://example.org/about?source=register",
                "activites": {"listSecteursActivites": [{"label": "Énergie"}]},
                "dirigeants": [{"prenom": "Prénom", "nom": "Démo", "fonction": "Directeur"}],
                "collaborateurs": [{"prenom": "Prénom", "nom": "Exemple"}],
                "clients": [{
                    "typeIdentifiantNational": "HATVP", "identifiantNational": "CLIENT",
                    "denomination": "Client Démo", "ancienClient": true,
                    "dateAjout": "01-03-2024 10:15", "dateDesactivation": "02-04-2025 16:20",
                    "dateCessation": "31/03/2025"
                }, {
                    "typeIdentifiantNational": "HATVP", "identifiantNational": "AUTRE",
                    "denomination": "Autre client Démo",
                    "dateAjout": "31-02-2024 10:15", "dateDesactivation": 2025,
                    "dateCessation": "03/06/2025"
                }],
                "exercices": [{"publicationCourante": {
                    "exerciceId": 10, "dateDebut": "01-01-2024", "dateFin": "31-12-2024",
                    "publicationDate": "10/02/2025 à 09:00:00", "montantDepense": "De 1 à 10 euros",
                    "activites": [{"publicationCourante": {
                        "identifiantFiche": "ACT-1", "objet": "Transition énergétique",
                        "publicationDate": "11/02/2025 à 13:15:00", "domainesIntervention": ["Énergie"],
                        "actionsRepresentationInteret": [{
                            "actionsMenees": ["Consulter"], "reponsablesPublics": ["Parlementaire"],
                            "decisionsConcernees": ["Loi"], "tiers": ["Pour le compte d'un tiers"]
                        }]
                    }}]
                }}]
            }, {
                "typeIdentifiantNational": "SIREN",
                "identifiantNational": "123456789",
                "denomination": "Organisation Démo",
                "categorieOrganisation": {"label": "Syndicat"},
                "activites": {"listSecteursActivites": [{"label": "Énergie"}, {"label": "Transport"}]}
            }]}
            """;

        var snapshot = await ReadAsync(export);

        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        Assert.Empty(organization.RegistryIdentifiers);
        Assert.Equal("https://example.org", Assert.Single(organization.Evidence.References));
        Assert.Equal(new[] { "Énergie", "Transport" }, organization.LobbyingSectors);
        Assert.Equal(new[] { "Association", "Syndicat" }, organization.LobbyingCategories);
        Assert.Equal(new[] { "$.publications[0]", "$.publications[1]" }, organization.LobbyingLocators);
        Assert.Equal("Représentant d’intérêts", organization.OriginalType);

        var exercise = Assert.Single(snapshot.Observations.OfType<LobbyingExerciseObservation>());
        Assert.Equal(10L, exercise.ExerciseId);
        Assert.Equal("De 1 à 10 euros", exercise.ExpenseBandEuro);
        Assert.Equal(organization.SourceEntityId, Assert.Single(exercise.Evidence.WithdrawalAliases!));

        var activity = Assert.Single(snapshot.Observations.OfType<LobbyingActivityObservation>());
        Assert.Equal(exercise.ExerciseId, activity.ExerciseId);
        Assert.Equal("Transition énergétique", activity.Subject);
        Assert.Equal(new DateOnly(2025, 2, 11), activity.Evidence.ObservedOn);
        Assert.Equal(new[] { organization.SourceEntityId, exercise.Evidence.ExternalId }, activity.Evidence.WithdrawalAliases);
        var action = Assert.Single(activity.Actions);
        Assert.Equal("Consulter", Assert.Single(action.Types));
        Assert.Equal("Parlementaire", Assert.Single(action.PublicOfficialCategories));
        Assert.Equal("Loi", Assert.Single(action.DecisionTypes));
        Assert.Equal("Pour le compte d'un tiers", Assert.Single(action.Beneficiaries));
        Assert.Equal($"{activity.Evidence.Locator}.actionsRepresentationInteret[0]", action.Locator);

        var clients = snapshot.Observations.OfType<LobbyingClientObservation>().ToArray();
        var client = Assert.Single(clients, row => row.Identifier == "CLIENT");
        Assert.True(client.IsFormer);
        Assert.Equal(new DateTime(2024, 3, 1, 10, 15, 0), client.AddedAt);
        Assert.Equal(new DateTime(2025, 4, 2, 16, 20, 0), client.DeactivatedAt);
        Assert.Equal(DateTimeKind.Unspecified, client.AddedAt!.Value.Kind);
        Assert.Equal(DateTimeKind.Unspecified, client.DeactivatedAt!.Value.Kind);
        Assert.Equal(new DateOnly(2025, 3, 31), client.CeasedOn);
        Assert.Null(client.Evidence.ObservedOn);
        Assert.Contains("lobbying:org:HATVP:CLIENT", client.Evidence.WithdrawalAliases!);

        var otherClient = Assert.Single(clients, row => row.Identifier == "AUTRE");
        Assert.Null(otherClient.IsFormer);
        Assert.Null(otherClient.AddedAt);
        Assert.Null(otherClient.DeactivatedAt);
        Assert.Equal(new DateOnly(2025, 6, 3), otherClient.CeasedOn);

        var management = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            role => role.PositionKind == "registered_management");
        var representative = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            role => role.PositionKind == "lobbying_representative");
        Assert.Equal("Directeur", management.Title);
        Assert.Equal("unknown", representative.TemporalStatus);
        var person = Assert.Single(snapshot.Observations.OfType<PersonObservation>(),
            row => row.SourceEntityId == management.PersonKey);
        Assert.Equal(management.Evidence.CarryWithdrawal, person.Evidence.CarryWithdrawal);
        Assert.Contains(organization.SourceEntityId, management.Evidence.WithdrawalAliases!);
        Assert.StartsWith($"{organization.SourceEntityId}:name:", management.Evidence.CarryWithdrawal);
        Assert.Equal(8, snapshot.Received);
        Assert.Equal(0, snapshot.Rejected);
    }

    [Theory]
    [InlineData("https://example.test/", true)]
    [InlineData("https://example.test/institution", false)]
    public async Task MapsDirectInstitutionalPresenceFromTheRegistration(string website, bool homepage)
    {
        var snapshot = await ReadAsync($$"""
            {"publications":[{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"Association"},
                "lienSiteWeb":"{{website}}","publierMonAdressePhysique":true,
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive","pays":"France"
            }]}
            """);

        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        var presence = Assert.IsType<OrganizationPresence>(organization.Presence);
        Assert.Equal(organization.IdentifierOrigin, presence.Origin);
        Assert.Equal(OrganizationExtent.Whole, presence.Extent);
        Assert.Equal(new OrganizationSite("example.test", homepage), Assert.Single(presence.Websites));
        Assert.Equal(OrganizationAddress.From("1 voie fictive", "00000", "Ville fictive", "FR"), presence.Address);
        Assert.Equal("https://example.test", Assert.Single(organization.Evidence.References));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"publierMonAdressePhysique\":false")]
    [InlineData(",\"publierMonAdressePhysique\":\"true\"")]
    public async Task WithholdsAddressesWithoutExplicitPublicationPermission(string permission)
    {
        var snapshot = await ReadAsync($$"""
            {"publications":[{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"Association"},
                "lienSiteWeb":"https://example.test",
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive","pays":"France"{{permission}}
            }]}
            """);

        var presence = Assert.IsType<OrganizationPresence>(Assert.Single(snapshot.Observations.OfType<OrganizationObservation>()).Presence);
        Assert.Null(presence.Address);
    }

    [Fact]
    public async Task ChecksAllPublicationsBeforeAttestingPresence()
    {
        var snapshot = await ReadAsync("""
            {"publications":[{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"Association"},
                "lienSiteWeb":"https://example.test/section","publierMonAdressePhysique":true,
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive","pays":"France"
            },{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"Association"},
                "lienSiteWeb":"https://example.test/","publierMonAdressePhysique":true,
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive","pays":"France"
            }]}
            """);

        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        var presence = Assert.IsType<OrganizationPresence>(organization.Presence);
        Assert.Equal(OrganizationExtent.Unspecified, presence.Extent);
        Assert.Equal(new OrganizationSite("example.test", false), Assert.Single(presence.Websites));
        Assert.Null(presence.Address);
        Assert.Equal(2, organization.LobbyingLocators!.Length);
    }

    [Fact]
    public async Task ReservesHostDeclaredOnlyInALaterPublicationWithoutAttestingHomepage()
    {
        var snapshot = await ReadAsync("""
            {"publications":[{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"Association"},
                "publierMonAdressePhysique":true,
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive","pays":"France"
            },{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"Association"},
                "lienSiteWeb":"https://example.test/","publierMonAdressePhysique":true,
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive","pays":"France"
            }]}
            """);

        var organization = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>());
        var presence = Assert.IsType<OrganizationPresence>(organization.Presence);
        Assert.Equal("$.publications[0]", organization.Evidence.Locator);
        Assert.Empty(organization.Evidence.References);
        Assert.Equal(OrganizationExtent.Unspecified, presence.Extent);
        Assert.Equal(new OrganizationSite("example.test", false), Assert.Single(presence.Websites));
        Assert.Null(presence.Address);
    }

    [Theory]
    [InlineData("https://example.test/?token=fiction", "Association", true)]
    [InlineData("https://example.test/#section", "Association", true)]
    [InlineData("https://user@example.test/", "Association", false)]
    [InlineData("https://example.test", "Travailleur indépendant", true)]
    public async Task WithholdsUnsafeOrNonInstitutionalAttestationsAndAddressesWithoutCountry(string website, string category, bool reservesHost)
    {
        var snapshot = await ReadAsync($$"""
            {"publications":[{
                "typeIdentifiantNational":"SIREN","identifiantNational":"123456782",
                "denomination":"Collectif fictif","categorieOrganisation":{"label":"{{category}}"},
                "lienSiteWeb":"{{website}}","publierMonAdressePhysique":true,
                "adresse":"1 voie fictive","codePostal":"00000","ville":"Ville fictive"
            }]}
            """);

        var presence = Assert.Single(snapshot.Observations.OfType<OrganizationObservation>()).Presence;
        if (reservesHost)
        {
            Assert.NotNull(presence);
            Assert.Equal(new OrganizationSite("example.test", false), Assert.Single(presence.Websites));
            Assert.Null(presence.Address);
        }
        else
        {
            Assert.Null(presence);
        }
    }

    [PostgreSqlTest.PostgreSqlFact]
    public Task ReplayingTheSameClientEditionAddsDatesAndPreservesWithdrawals() =>
        PostgreSqlTest.WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var current = (await ReadAsync("""
                {"publications":[{
                    "typeIdentifiantNational":"HATVP","identifiantNational":"ORG","denomination":"Organisation Démo",
                    "clients":[{
                        "typeIdentifiantNational":"HATVP","identifiantNational":"CLIENT","denomination":"Client Démo",
                        "dateAjout":"01-03-2024 10:15","dateDesactivation":"02-04-2025 16:20","dateCessation":"31/03/2025"
                    },{
                        "typeIdentifiantNational":"HATVP","identifiantNational":"RETRAIT","denomination":"Client retiré"
                    }]
                }]}
                """)) with { MinimumCoverage = new Dictionary<string, int> { ["lobbying_client"] = 1 } };
            var previous = current with
            {
                Document = current.Document with { Version = "agora_repertoire_opendata.json:lobbying-facts-v5" },
                Observations = current.Observations.Select(StripClientDates).ToArray()
            };
            static Observation StripClientDates(Observation observation) => observation is LobbyingClientObservation client
                ? client with { AddedAt = null, DeactivatedAt = null, CeasedOn = null } : observation;

            Assert.Equal("accepted", (await store.AcceptAsync(previous, default)).Outcome);
            await store.WithdrawAsync("lobbying", "observation", "lobbying:org:HATVP:RETRAIT", default);

            var replay = await store.AcceptAsync(current, default);
            Assert.Equal("accepted", replay.Outcome);
            Assert.Equal(2L, replay.Revision);
            Assert.Equal("unchanged", (await store.AcceptAsync(current, default)).Outcome);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("""
                SELECT count(*) FROM ingestion.lobbying_client_observation
                WHERE batch_id = @BatchId
                """, new { replay.BatchId }));
            Assert.True(await db.ExecuteScalarAsync<bool>("""
                SELECT EXISTS (
                    SELECT FROM ingestion.lobbying_client_observation
                    WHERE batch_id = @BatchId AND identifier = 'CLIENT' AND is_former IS NULL
                      AND added_at = timestamp '2024-03-01 10:15'
                      AND deactivated_at = timestamp '2025-04-02 16:20'
                      AND ceased_on = date '2025-03-31'
                )
                """, new { replay.BatchId }));
        });

    [PostgreSqlTest.PostgreSqlFact]
    public Task ReplayingAPreviousExportPreservesTheCorrection() =>
        PostgreSqlTest.WithDatabase(async (dataSource, db) =>
        {
            var store = new SnapshotStore(dataSource);
            var first = await ReadAsync("""
                {"publications":[{"typeIdentifiantNational":"HATVP","identifiantNational":"ORG","denomination":"Initiale"}]}
                """);
            var second = await ReadAsync("""
                {"publications":[{"typeIdentifiantNational":"HATVP","identifiantNational":"ORG","denomination":"Corrigée"}]}
                """);
            var now = DateTimeOffset.UtcNow;
            static ObservationSnapshot At(ObservationSnapshot input, DateTimeOffset date) => input with
            {
                MinimumCoverage = new Dictionary<string, int> { ["organization"] = 1 },
                Document = input.Document with { ProviderUpdatedAt = date }
            };

            Assert.Equal("accepted", (await store.AcceptAsync(At(first, now), default)).Outcome);
            Assert.Equal("accepted", (await store.AcceptAsync(At(second, now.AddDays(1)), default)).Outcome);
            Assert.Equal("unchanged", (await store.AcceptAsync(At(first, now.AddDays(2)), default)).Outcome);
            var nextReader = first with
            {
                Document = first.Document with { Version = "agora_repertoire_opendata.json:lobbying-facts-v8" }
            };
            Assert.Equal("unchanged", (await store.AcceptAsync(At(nextReader, now.AddDays(3)), default)).Outcome);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT revision FROM ingestion.source WHERE key = 'lobbying'"));
        });

    private static Task<ObservationSnapshot> ReadAsync(string export) =>
        new LobbyingPeopleObservations(new LobbyingConnector(new ExportResponse(export), TimeProvider.System))
            .ReadAsync(CancellationToken.None);

    private sealed class ExportResponse(string export) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(export, Encoding.UTF8, "application/json")
            });
    }
}
