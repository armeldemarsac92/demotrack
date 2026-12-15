using System.Net;
using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpInterestTests
{
    [Fact]
    public async Task ReadsPublishedDirectHoldingsAndKeepsTheFilingDate()
    {
        const string rows = """
            <items>
              <items><nomSociete>Atelier A</nomSociete><capitalDetenu>12,500000000000000000000001 %</capitalDetenu>
              <nombreParts>1&#x202F;200</nombreParts><evaluation>1&#xA0;400,05 €</evaluation></items>
              <items><nomSociete>SCI [Données non publiées]</nomSociete><nombreParts>2</nombreParts></items>
              <items><nomSociete>Atelier B</nomSociete><capitalDetenu>0</capitalDetenu>
              <nombreParts>0</nombreParts><evaluation>EUR 0</evaluation></items>
              <items><nomSociete>Atelier C</nomSociete><capitalDetenu>0,00000000000000000000000000001</capitalDetenu>
              <nombreParts>3,5</nombreParts><evaluation>4500</evaluation>
              <evaluation><montant>500 EUR</montant></evaluation></items>
            </items><neant>false</neant>
            """;
        var filing = Declaration(1, "DI", rows);
        var snapshot = await ReadAsync(filing + Declaration(2, "DIA", "<items><unexpected /></items><neant>1</neant>")
            + Declaration(3, "DSP", "<unexpected />") + filing);

        Assert.Equal(1, snapshot.Excluded);
        Assert.Equal(1, snapshot.Duplicates);
        Assert.Collection(snapshot.Declarations, declaration =>
        {
            Assert.Equal("2025-02-01", declaration.FiledAt?.Value);
            Assert.Collection(declaration.FinancialParticipations,
                row =>
                {
                    const string locator = "/declarations/declaration[1]/participationFinanciereDto/items[1]/items[1]";
                    Assert.Equal(locator, row.Locator);
                    Assert.Equal(new HatvpField("Atelier A", $"{locator}/nomSociete"), row.Issuer);
                    Assert.Equal(12.500000000000000000000001m, row.CapitalPercentage);
                    Assert.Equal(1200m, row.ShareCount);
                    Assert.Equal(1400.05m, row.ValuationEuro);
                },
                row =>
                {
                    Assert.EndsWith("/items[3]", row.Locator);
                    Assert.Equal(0m, row.CapitalPercentage);
                    Assert.Equal(0m, row.ShareCount);
                    Assert.Equal(0m, row.ValuationEuro);
                },
                row =>
                {
                    Assert.Null(row.CapitalPercentage);
                    Assert.Null(row.ShareCount);
                    Assert.Null(row.ValuationEuro);
                });
        }, declaration => Assert.Empty(declaration.FinancialParticipations));
    }

    [Theory]
    [InlineData("<items><unexpected /></items>", "structure")]
    [InlineData("<neant>true</neant><neant>false</neant>", "indicateur néant")]
    [InlineData("<items><items><nomSociete>A</nomSociete><nomSociete>B</nomSociete></items></items>", "champ de déclaration en double")]
    public async Task RejectsInvalidFinancialSectionsOnPublishedDeclarations(string section, string expectedMessage)
    {
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(Declaration(1, "DI", section)));

        Assert.Contains(expectedMessage, exception.Message);
    }

    private static string Declaration(int version, string type, string section) => $"""
        <declaration>
          <uuid>0517ea1f-23bc-4ac7-a46a-92e961b54d93</uuid><declarationVersion>{version}</declarationVersion>
          <dateDepot>01/02/2025</dateDepot>
          <participationFinanciereDto>{section}</participationFinanciereDto>
          <biensImmobiliersDto><participationFinanciereDto><items><items><nomSociete>Hors périmètre</nomSociete>
          </items></items></participationFinanciereDto></biensImmobiliersDto>
          <general><typeDeclaration><id>{type}</id></typeDeclaration>
          <declarant><prenom>Prénom</prenom><nom>Exemple</nom></declarant></general>
        </declaration>
        """;

    private static Task<HatvpSnapshot> ReadAsync(string declarations)
    {
        var connector = new HatvpConnector(new ExportFactory($"<declarations>{declarations}</declarations>"), TimeProvider.System);
        return connector.ReadAsync(CancellationToken.None);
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
