using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpMobilityOpinionTests
{
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task ReplacesAnOfficialUnavailableOpinionWithAnEmptySnapshot(HttpStatusCode status)
    {
        const string number = "2026-A-203";
        const string url = "https://www.hatvp.fr/wordpress/wp-content/uploads/2026/12/avis.pdf";
        var opinionOn = new DateOnly(2026, 9, 22);
        var scope = $"ethics:{number}:{Hash(url)}";
        var catalogue = new ObservationDocument("catalogue", "1", "HATVP", "Catalogue", EthicsConnector.CatalogueUrl,
            "Conditions HATVP", DateTimeOffset.UnixEpoch, null, "catalogue-sha256");
        var opinion = new EthicsOpinionObservation(new ObservationEvidence(scope, "Tableau", "official_record",
            opinionOn, [url], Document: catalogue), number, opinionOn, "Reconversion professionnelle (agent)", null, url);
        using var provider = new UnavailableResponse(status);
        var connector = new HatvpMobilityOpinionConnector(provider, TimeProvider.System);

        Assert.True(HatvpMobilityOpinionObservations.IsCandidate(opinion));
        var (document, unavailable) = await connector.ReadDocumentAsync(opinion, CancellationToken.None);
        Assert.Null(document);
        var snapshot = HatvpMobilityOpinionObservations.BuildSnapshot(opinion, Assert.IsType<HatvpMobilityOpinion>(unavailable));

        Assert.Equal("hatvp-mobility-opinions", snapshot.Source);
        Assert.Equal(scope, snapshot.PublicationScope);
        Assert.Equal($"hatvp-mobility-opinions:{scope}", snapshot.Document.ExternalId);
        Assert.Equal(("unavailable", url, Hash($"{url}:unavailable")),
            (snapshot.Document.Version, snapshot.Document.Url, snapshot.Document.Sha256));
        Assert.Empty(snapshot.Observations);
        Assert.Equal((0, 0), (snapshot.Received, snapshot.Rejected));
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class UnavailableResponse(HttpStatusCode status) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request });
    }
}
