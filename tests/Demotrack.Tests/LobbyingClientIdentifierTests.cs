using System.Net;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class LobbyingClientIdentifierTests
{
    private const string Siren = "987654324";
    private const string Registrant = "lobbying:org:HATVP:ORG";
    private const string Client = Registrant + ":client:SIREN:" + Siren;

    [Fact]
    public async Task MapsTheDeclaredClientSirenAndRetainsWithdrawalAliases()
    {
        const string export = """
            {"publications":[{
                "typeIdentifiantNational":"HATVP","identifiantNational":"ORG","denomination":"Déclarant",
                "clients":[{
                    "typeIdentifiantNational":"SIREN","identifiantNational":"987654324","denomination":"Mandant"
                },{
                    "typeIdentifiantNational":"SIREN","identifiantNational":"123456789","denomination":"Numéro erroné"
                }]
            }]}
            """;
        var snapshot = await new LobbyingPeopleObservations(new LobbyingConnector(new ExportResponse(export), TimeProvider.System))
            .ReadAsync(default);
        var clients = snapshot.Observations.OfType<LobbyingClientObservation>().ToArray();
        var client = Assert.Single(clients, entry => entry.Identifier == Siren);
        Assert.Equal(new AttestationOrigin("declarant:" + Registrant, Client, true), client.IdentifierOrigin);
        Assert.Equal(new[] { Registrant, "lobbying:org:SIREN:" + Siren }, client.Evidence.WithdrawalAliases);
        Assert.Null(Assert.Single(clients, entry => entry.Identifier != Siren).IdentifierOrigin);
    }

    [Fact]
    public void RestoresOnlyTheNativeClientProofOfTheExactRegistrant()
    {
        var record = NativeRecord();
        var origin = new AttestationOrigin("declarant:" + Registrant, Client, true);
        Assert.Equal(origin, LobbyingPeopleObservations.RestoreClientOrigin(record));
        Assert.True(LobbyingClientIdentifiers.IsEligible(record, origin));
        Assert.Equal(new[] { Registrant, "lobbying:org:SIREN:" + Siren }, LobbyingPeopleObservations.ClientWithdrawalAliases(record));
        Assert.Null(LobbyingPeopleObservations.RestoreClientOrigin(record with { Locator = "$.publications[8].clients[0]" }));
        Assert.Null(LobbyingPeopleObservations.RestoreClientOrigin(record with { ClientRecordId = "other-proof" }));
        Assert.Null(LobbyingPeopleObservations.RestoreClientOrigin(record with { DocumentUrl = "https://example.test/copy" }));
    }

    [Fact]
    public void AdmissionUsesADirectOriginAndPublicProofsInOneEffectiveDocument()
    {
        var record = NativeRecord() with
        {
            Source = "independent-register",
            DocumentSource = "independent-register",
            ExternalId = "form-92-client-4",
            ClientRecordId = "form-92-client-4",
            Locator = "rubrique 4",
            OrganizationKey = "decl-52",
            RegistrantExternalId = "form-92",
            RegistrantRecordId = "form-92",
            RegistrantLocator = "formulaire 92",
            RegistrantLocators = null,
            DocumentUrl = "https://example.test/register",
            BatchUrl = "https://example.test/register"
        };
        var origin = new AttestationOrigin("declaration:52", "form-92-client-4", true);
        Assert.Null(LobbyingPeopleObservations.RestoreClientOrigin(record));
        Assert.True(LobbyingClientIdentifiers.IsEligible(record, origin));
        Assert.False(LobbyingClientIdentifiers.IsEligible(record, origin with { IsOriginal = false }));
        Assert.False(LobbyingClientIdentifiers.IsEligible(record, null));
        Assert.False(LobbyingClientIdentifiers.IsEligible(record with { RegistrantVisibility = "restricted" }, origin));
        Assert.False(LobbyingClientIdentifiers.IsEligible(record with { RegistrantDocumentId = 4 }, origin));
        Assert.False(LobbyingClientIdentifiers.IsEligible(record with { Identifier = "123456789" }, origin));
    }

    private static RecordedLobbyingClient NativeRecord() => new()
    {
        ObservationId = 1,
        RegistrantObservationId = 2,
        OrganizationKey = Registrant,
        IdentifierType = "SIREN",
        Identifier = Siren,
        Source = "lobbying",
        Scope = "",
        Mode = "snapshot",
        ExternalId = Client,
        ClientRecordId = Client,
        Locator = "$.publications[1].clients[0]",
        ClientAssertion = "declaration",
        ClientVisibility = "public",
        RegistrantKind = "registered_interest_organization",
        RegistrantExternalId = Registrant,
        RegistrantRecordId = Registrant,
        RegistrantLocator = "$.publications[0]",
        RegistrantLocators = ["$.publications[0]", "$.publications[1]"],
        RegistrantAssertion = "declaration",
        RegistrantVisibility = "public",
        DocumentId = 3,
        RegistrantDocumentId = 3,
        DocumentSource = "lobbying",
        DocumentUrl = LobbyingConnector.ExportUrl,
        BatchUrl = LobbyingConnector.ExportUrl
    };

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
