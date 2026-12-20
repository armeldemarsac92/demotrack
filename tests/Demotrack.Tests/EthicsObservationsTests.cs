using System.Net;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class EthicsObservationsTests
{
    private const string Prefix = "https://www.hatvp.fr/wordpress/wp-content/uploads/2024/01/";

    [PostgreSqlFact]
    public Task CatalogueCorrectionAndWithdrawalKeepTheIndependentReference() =>
        WithDatabase(async (dataSource, db) =>
        {
            using var provider = new CatalogueProvider();
            var import = new EthicsObservations(new EthicsConnector(provider, TimeProvider.System), dataSource);
            var projection = new IdentityProjection(dataSource);
            var token = CancellationToken.None;

            async Task<SnapshotResult> Collect(string[] references, bool separateOpinions = false)
            {
                provider.Payload = """
                    <table id="table-deliberations">
                    <thead><tr><th>Date</th><th>N° de délibération</th><th>Type de document</th><th>Mots-clés</th><th>Sens de l'avis</th></tr></thead>
                    <tbody>
                    """ + string.Concat(references.Select((url, index) => $"""
                    <tr><td>2024/01/15</td><td><a href="{Prefix + url}">2024-{(separateOpinions ? 9999 - index : 9999)}</a></td>
                    <td>Reconversion professionnelle (agent)</td><td></td><td>Compatible</td></tr>
                    """)) + "</tbody></table>";
                var accepted = await import.ImportAsync(token);
                if (accepted.Outcome == "accepted")
                    await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value,
                        EthicsConnector.Source, accepted.Revision), token);
                return accepted;
            }

            async Task<string[]> PublicReferences() => (await db.QueryAsync<string>("""
                SELECT e.reference_url FROM read_model.prevention_proof p
                JOIN ingestion.ethics_opinion_observation e ON e.observation_id = p.id
                ORDER BY e.reference_url
                """)).ToArray();

            Assert.Equal("accepted", (await Collect(["first.pdf", "second.pdf"])).Outcome);
            Assert.Equal([Prefix + "first.pdf", Prefix + "second.pdf"], await PublicReferences());
            var measures = await CanonicalPreventionRepository.ReadAsync(dataSource, "avis", null, 0, 10, token);
            var catalogue = Assert.Single(measures[0].Sources);
            Assert.True(catalogue.PublicReference);
            Assert.Equal($"ethics:catalogue:{catalogue.Sha256}", catalogue.Id);
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(
                "SELECT count(*) FROM knowledge.enrichment_request WHERE kind = 'hatvp-mobility-opinions'"));
            Assert.Equal("unchanged", (await Collect(["first.pdf", "second.pdf"])).Outcome);
            Assert.Equal("rejected", (await Collect(["second.pdf"])).Outcome);
            Assert.Equal("accepted", (await Collect(["corrected.pdf", "second.pdf"])).Outcome);
            Assert.Equal([Prefix + "corrected.pdf", Prefix + "second.pdf"], await PublicReferences());
            await new SnapshotStore(dataSource).WithdrawAsync(EthicsConnector.Source, "document", Prefix + "corrected.pdf", token);
            Assert.Equal([Prefix + "second.pdf"], await PublicReferences());

            // One distinct opinion disappears while the rest of the catalogue is intact.
            string[] documents = ["second.pdf", "third.pdf", "fourth.pdf", "fifth.pdf", "omitted.pdf"];
            Assert.Equal("accepted", (await Collect(documents, true)).Outcome);
            Assert.Equal("accepted", (await Collect(documents[..^1], true)).Outcome);
            Assert.Contains(Prefix + "omitted.pdf", await PublicReferences());
            await new SnapshotStore(dataSource).WithdrawAsync(EthicsConnector.Source, "document", Prefix + "omitted.pdf", token);
            Assert.DoesNotContain(Prefix + "omitted.pdf", await PublicReferences());
        });

    private sealed class CatalogueProvider : HttpMessageHandler, IHttpClientFactory
    {
        public string Payload { private get; set; } = "";
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(Payload, Encoding.UTF8, "text/html")
            });
    }
}
