using System.Net;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class LobbyingPeopleObservationsTests
{
    [Theory]
    [InlineData(", \"nomUsage\": \"  Cléantech for FRANCE  \"", "  Cléantech for FRANCE  ")]
    [InlineData(", \"nomUsage\": \"\"", null)]
    [InlineData(", \"nomUsage\": null", null)]
    [InlineData("", null)]
    public async Task MapsCurrentUsageNameSeparatelyFromTheRegistrationName(string field, string? expected)
    {
        var export = $$"""
            {"publications": [
                {"typeIdentifiantNational": "SIREN", "identifiantNational": "979388998",
                 "denomination": "Cleantech Group France"{{field}}}
            ]}
            """;
        var source = new LobbyingPeopleObservations(new LobbyingConnector(new ExportResponse(export), TimeProvider.System));

        var snapshot = await source.ReadAsync(CancellationToken.None);

        Assert.EndsWith(":lobbying-facts-v4", snapshot.Document.Version);
        var organization = Assert.IsType<OrganizationObservation>(Assert.Single(snapshot.Observations));
        Assert.Equal(expected, organization.UsageName);
        Assert.Equal("Cleantech Group France", organization.DisplayName);
        Assert.Equal("lobbying:org:SIREN:979388998", organization.SourceEntityId);
        Assert.Equal("$.publications[0]", organization.Evidence.Locator);
        Assert.Equal("siren:979388998", Assert.Single(organization.RegistryIdentifiers));
        Assert.Empty(organization.FormerNames);
        Assert.Null(organization.Acronym);
    }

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
