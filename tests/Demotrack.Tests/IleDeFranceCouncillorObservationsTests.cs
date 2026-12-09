using System.Net;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class IleDeFranceCouncillorObservationsTests
{
    [Fact]
    public async Task MapsCorrectedDirectoryExportWithTheSameMandateId()
    {
        const string export = """
            [{"id":42,"mandature":"2021-2028","prenom":"Alix","nom":"Durand",
              "date_debut_mandat":"2021-07-02","fonction_executif":"Secrétaire"}]
            """;
        var correctedExport = export.Replace("Secrétaire", "Vice-présidente", StringComparison.Ordinal);
        using var provider = new ExportResponse(export, correctedExport);
        var source = new IleDeFranceCouncillorObservations(provider, TimeProvider.System);

        var original = await source.ReadAsync(CancellationToken.None);
        var correction = await source.ReadAsync(CancellationToken.None);

        Assert.Equal(original.Document.ExternalId, correction.Document.ExternalId);
        Assert.Equal("json-export-v2", correction.Document.Version);
        Assert.NotEqual(original.Document.Sha256, correction.Document.Sha256);
        Assert.True(original.TrackDocumentCorrections);
        Assert.True(correction.TrackDocumentCorrections);
        var originalMandate = Assert.Single(original.Observations.OfType<PositionObservation>(),
            position => position.PositionKind == "elected_mandate");
        var correctedMandate = Assert.Single(correction.Observations.OfType<PositionObservation>(),
            position => position.PositionKind == "elected_mandate");
        Assert.Equal(originalMandate.Evidence.ExternalId, correctedMandate.Evidence.ExternalId);
        Assert.Equal(AffiliationIdentityRole.Mention, correctedMandate.AffiliationIdentityRole);
        Assert.Equal(DateOnly.FromDateTime(correction.Document.CollectedAt.UtcDateTime), correctedMandate.Evidence.ObservedOn);
        var council = Assert.Single(correction.Observations.OfType<OrganizationObservation>());
        Assert.Equal("insee:region:11", Assert.Single(council.RegistryIdentifiers));
        var executive = Assert.Single(correction.Observations.OfType<PositionObservation>(),
            position => position.PositionKind == "documented_position");
        Assert.Equal("Vice-présidente", executive.Title);
        Assert.Null(executive.AffiliationIdentityRole);
    }

    private sealed class ExportResponse(params string[] exports) : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Queue<string> _exports = new(exports);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_exports.Dequeue()) });
    }
}
