using System.Net;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpInterestTests
{
    [Fact]
    public async Task MapsDeclaredHoldingsWithStableKeysAndExactEvidence()
    {
        const string first = """
            <items><nomSociete>Atelier A</nomSociete><capitalDetenu>12,5 %</capitalDetenu>
            <nombreParts>120</nombreParts><evaluation>1400</evaluation><commentaire>Hors projection</commentaire></items>
            """;
        const string distinct = """
            <items><nomSociete>Atelier A</nomSociete><capitalDetenu>25</capitalDetenu>
            <nombreParts>50</nombreParts><evaluation>750 EUR</evaluation></items>
            """;
        const string otherIssuer = """<items><nomSociete>Atelier B</nomSociete><nombreParts>20</nombreParts></items>""";
        const string withheld = """
            <items><nomSociete>Donnée non publiée</nomSociete><nombreParts>20</nombreParts></items>
            <items><nomSociete>[Données non publiées]</nomSociete><nombreParts>20</nombreParts></items>
            <items><nomSociete>SCI [Données non publiées]</nomSociete><nombreParts>20</nombreParts></items>
            """;
        var (filing, interests) = await ReadAsync(first + distinct + first + otherIssuer + withheld);
        var (_, reordered) = await ReadAsync(distinct + first + withheld + otherIssuer + first);

        Assert.Equal(4, interests.Length);
        Assert.Equal(interests.Select(interest => interest.Evidence.ExternalId).Order(),
            reordered.Select(interest => interest.Evidence.ExternalId).Order());
        Assert.Equal(4, interests.Select(interest => interest.Evidence.ExternalId).Distinct().Count());
        Assert.All(interests, interest =>
        {
            Assert.Equal(filing.Evidence.ExternalId, interest.DeclarationKey);
            Assert.Equal(filing.PersonKey, interest.PersonKey);
            Assert.Contains(interest.Evidence.WithdrawalKeys!, key => key.Scope == "document" && key.Key == filing.ProviderId);
            Assert.Equal("declaration", interest.Evidence.AssertionKind);
            Assert.Null(interest.Evidence.ObservedOn);
        });

        var firstHolding = interests[0];
        Assert.EndsWith("/participationFinanciereDto/items[1]/items[1]", firstHolding.Evidence.Locator);
        Assert.Equal(12.5m, firstHolding.CapitalPercentage);
        Assert.Equal(120m, firstHolding.ShareCount);
        Assert.Null(firstHolding.ValuationEuro);
        Assert.Equal(750m, interests[1].ValuationEuro);
        Assert.Equal(CarryKey(firstHolding), CarryKey(interests[2]));
        Assert.Equal(CarryKey(firstHolding), CarryKey(interests[1]));
        Assert.NotEqual(CarryKey(firstHolding), CarryKey(interests[3]));
    }

    [Fact]
    public async Task NoHoldingsSectionDoesNotPublishRows()
    {
        var (_, interests) = await ReadAsync(
            """<items><nomSociete>Atelier A</nomSociete><capitalDetenu>0</capitalDetenu></items>""", none: true);

        Assert.Empty(interests);
    }

    private static ObservationWithdrawalKey CarryKey(InterestObservation interest) =>
        Assert.Single(interest.Evidence.WithdrawalKeys!, key => key.CarryForward);

    private static async Task<(DeclarationObservation Filing, InterestObservation[] Interests)> ReadAsync(
        string rows, bool none = false)
    {
        var xml = $"""
            <declarations><declaration>
            <uuid>0517ea1f-23bc-4ac7-a46a-92e961b54d93</uuid><declarationVersion>2</declarationVersion>
            <dateDepot>01/02/2025</dateDepot>
            <participationFinanciereDto><items>{rows}</items><neant>{(none ? "true" : "false")}</neant></participationFinanciereDto>
            <general><typeDeclaration><id>DI</id></typeDeclaration>
            <declarant><prenom>Prénom</prenom><nom>Exemple</nom></declarant></general>
            </declaration></declarations>
            """;
        var source = new HatvpConnector(new ExportFactory(xml), TimeProvider.System);
        var snapshot = HatvpObservations.BuildSnapshot(await source.ReadAsync(CancellationToken.None), CancellationToken.None);
        Assert.Equal("declarations.xml:v4", snapshot.Document.Version);
        return (Assert.Single(snapshot.Observations.OfType<DeclarationObservation>()),
            snapshot.Observations.OfType<InterestObservation>().ToArray());
    }

    private sealed class ExportFactory(string xml) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ExportHandler(xml));
    }

    private sealed class ExportHandler(string xml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            });
    }
}
