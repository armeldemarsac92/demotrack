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

        Assert.EndsWith(":lobbying-facts-v5", snapshot.Document.Version);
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
                    "denomination": "Client Démo", "ancienClient": true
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

        var client = Assert.Single(snapshot.Observations.OfType<LobbyingClientObservation>());
        Assert.True(client.IsFormer);
        Assert.Contains("lobbying:org:HATVP:CLIENT", client.Evidence.WithdrawalAliases!);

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
        Assert.Equal(7, snapshot.Received);
        Assert.Equal(0, snapshot.Rejected);
    }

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
