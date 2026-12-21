using System.Net;
using System.Text;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpInterestTests
{
    private const string ManagementRows = "/declarations/declaration[1]/participationDirigeantDto/items[1]";

    [Fact]
    public async Task DistinguishesDeclaredTitlesFromGeneratedFallbacks()
    {
        var export = await ReadAsync(Declaration(1, "DI", "<neant>true</neant>", """
            <participationDirigeantDto><items>
              <items><nomSociete>Atelier A</nomSociete><activite>Fonction dirigeante déclarée</activite></items>
              <items><nomSociete>Atelier B</nomSociete></items>
            </items></participationDirigeantDto>
            """));
        var positions = HatvpObservations.BuildSnapshot(export, default).Observations.OfType<PositionObservation>();

        Assert.Collection(positions,
            declared =>
            {
                Assert.Equal("Fonction dirigeante déclarée", declared.Title);
                Assert.False(declared.TitleIsPlaceholder);
            },
            generated =>
            {
                Assert.Equal("Fonction dirigeante déclarée", generated.Title);
                Assert.True(generated.TitleIsPlaceholder);
            });
    }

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

    [Fact]
    public async Task SelectSendsOnlyApprovedRowsAndFields()
    {
        var snapshot = await ReadManagementRowsAsync();
        const string locator = ManagementRows + "/items[1]";

        var input = Assert.Single(HatvpDeclarationFields.Select(snapshot, Approval(snapshot, (locator, false)))!);

        Assert.Equal(locator, input.Locator);
        Assert.Equal(locator + "/activite", input.Declaration.Field);
        Assert.Equal("Direction technique", Assert.Single(input.Passages));
        Assert.Null(input.Declaration.Employer);
        Assert.DoesNotContain(input.Aliases, alias => alias.StartsWith("observation:hatvp:org:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelectRefusesAnUnapprovedSnapshotOrAnAbsentRow()
    {
        var snapshot = await ReadManagementRowsAsync();
        const string locator = ManagementRows + "/items[1]";
        var approval = Approval(snapshot, (locator, false));

        Assert.Null(HatvpDeclarationFields.Select(snapshot, approval with { Sha256 = new string('0', 64) }));
        Assert.Null(HatvpDeclarationFields.Select(snapshot,
            Approval(snapshot, (locator, false), (ManagementRows + "/items[4]", false))));
    }

    [Fact]
    public async Task SelectAppliesAnExplicitSectionApprovalToSuccessiveEditions()
    {
        const string prefix = HatvpDeclarationFields.Authorizations + ":0";
        const string activities = """
            <participationDirigeantDto><items><items>
              <nomSociete>Atelier A</nomSociete><activite>Direction technique</activite>
            </items></items></participationDirigeantDto>
            <activConsultantDto><items><items>
              <nomEmployeur>Atelier B</nomEmployeur><description>Conseil</description>
            </items></items></activConsultantDto>
            """;
        var first = await ReadAsync(Declaration(1, "DI", "<neant>true</neant>", activities));
        var second = await ReadAsync(Declaration(2, "DI", "<neant>true</neant>", activities));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [prefix + ":Reference"] = "test-section-approval",
            [prefix + ":Destination"] = new string('a', 64),
            [prefix + ":AllEditions"] = "true",
            [prefix + ":Sections:0:Section"] = "participationDirigeantDto",
            [prefix + ":Sections:0:IncludeOrganization"] = "false"
        }).Build();

        Assert.NotEqual(first.Document.Sha256, second.Document.Sha256);
        foreach (var snapshot in new[] { first, second })
        {
            var approval = HatvpDeclarationFields.Find(configuration, snapshot.Document.Sha256);
            Assert.NotNull(approval);
            Assert.False(approval.MayPublish);
            Assert.Equal(snapshot.Document.Sha256, approval.Sha256);
            var input = Assert.Single(HatvpDeclarationFields.Select(snapshot, approval)!);
            Assert.Equal(ManagementRows + "/items[1]", input.Locator);
            Assert.Equal("Direction technique", Assert.Single(input.Passages));
            Assert.Null(input.Declaration.Employer);
        }

        configuration[prefix + ":MayPublish"] = "true";
        Assert.True(HatvpDeclarationFields.Find(configuration, second.Document.Sha256)?.MayPublish);
        configuration[prefix + ":Destination"] = null;
        Assert.Null(HatvpDeclarationFields.Find(configuration, second.Document.Sha256));
        configuration[prefix + ":Destination"] = new string('a', 64);
        configuration[prefix + ":AllEditions"] = "false";
        Assert.Null(HatvpDeclarationFields.Find(configuration, second.Document.Sha256));
        configuration[prefix + ":AllEditions"] = "true";
        configuration[prefix + ":Sections:0:Section"] = "participationFinanciereDto";
        Assert.Null(HatvpDeclarationFields.Find(configuration, second.Document.Sha256));
        configuration[prefix + ":Sections:0:Section"] = "participationDirigeantDto";
        configuration[prefix + ":Sections:1:Section"] = "participationDirigeantDto";
        Assert.Null(HatvpDeclarationFields.Find(configuration, second.Document.Sha256));
    }

    [Fact]
    public async Task SelectKeepsDuplicateIdentitiesAndAcceptsARowWithoutCompany()
    {
        var snapshot = await ReadManagementRowsAsync();
        const string firstLocator = ManagementRows + "/items[1]";
        const string secondLocator = ManagementRows + "/items[2]";
        const string noCompanyLocator = ManagementRows + "/items[3]";
        var approval = Approval(snapshot, (firstLocator, true), (secondLocator, true), (noCompanyLocator, true));
        var filing = MappedDeclaration.Map(Assert.Single(snapshot.Declarations));
        var sharedOrigin = Assert.Single(filing.Positions).Id;

        var inputs = HatvpDeclarationFields.Select(snapshot, approval)!;
        var first = Assert.Single(inputs, input => input.Locator == firstLocator);
        var second = Assert.Single(inputs, input => input.Locator == secondLocator);
        var noCompany = Assert.Single(inputs, input => input.Locator == noCompanyLocator);

        Assert.Equal(sharedOrigin, first.Declaration.Origin);
        Assert.Equal(sharedOrigin, second.Declaration.Origin);
        Assert.NotEqual(first.Declaration.Identity, second.Declaration.Identity);
        Assert.Contains("observation:" + sharedOrigin, first.Aliases);
        Assert.Contains("observation:" + sharedOrigin, second.Aliases);
        Assert.Equal(firstLocator + "/nomSociete", first.Declaration.Employer);
        Assert.Equal(new[] { "Direction technique", "Atelier A" }, first.Passages);
        Assert.Equal(filing.Id, noCompany.Declaration.Origin);
        Assert.Equal(noCompanyLocator, noCompany.Declaration.Identity);
        Assert.Null(noCompany.Declaration.Employer);
        Assert.Equal("12/2024", noCompany.Declaration.Start?.Texte);
        Assert.Equal("2024-12", noCompany.Declaration.Start?.Valeur);
        Assert.Equal("après la mission", noCompany.Declaration.End?.Texte);
        Assert.Null(noCompany.Declaration.End?.Valeur);
        Assert.False(noCompany.Declaration.Retained);
        Assert.Contains("document:" + noCompanyLocator + "/dateDebut", noCompany.Aliases);
        Assert.Contains("document:" + noCompanyLocator + "/dateFin", noCompany.Aliases);
        Assert.Contains("document:" + noCompanyLocator + "/conservee", noCompany.Aliases);
        Assert.Equal("Direction de projet", Assert.Single(noCompany.Passages));
    }

    [Fact]
    public async Task AShorterAnswerDoesNotGiveTheLastRoleThePeriodAndEmployerOfTheWholeLine()
    {
        const string text = "Direction technique puis direction commerciale";
        const string title = "Direction technique";
        var snapshot = await ReadManagementRowsAsync();
        var input = Assert.Single(HatvpDeclarationFields.Select(snapshot, Approval(snapshot, (ManagementRows + "/items[1]", true)))!);
        input = input with { Passages = [text, "Atelier A"] };
        RawFact[] raw = [new(title, [new(1, text)])];
        var fact = new NormalizedFact(1, "exercice", "affirme", Fonction: title);
        var review = new PositionReview(title, null, null, null, true, false, [new(1, text)]);

        var role = Assert.IsType<PositionVerification>(input.Declaration.Verify(1, fact, raw, input, review, Guid.NewGuid(), true));

        Assert.Null(role.StartsOn);
        Assert.Null(role.Organization);
        Assert.DoesNotContain("document:" + input.Locator + "/dateDebut", role.Aliases!);
        var wrongCitation = review with { Preuves = [new(1, "Direction technique et commerciale")] };
        Assert.Null(input.Declaration.Verify(1, fact, raw, input, wrongCitation, Guid.NewGuid(), true));
    }

    [Fact]
    public async Task AConfirmedSingleRoleUsesCompatibleDatesAndExposesConflictsWithoutInventingADay()
    {
        const string title = "Direction technique";
        var snapshot = await ReadManagementRowsAsync();
        var input = Assert.Single(HatvpDeclarationFields.Select(snapshot, Approval(snapshot, (ManagementRows + "/items[1]", true)))!);
        RawFact[] raw = [new(title, [new(1, title)])];
        var fact = new NormalizedFact(1, "exercice", "affirme", Fonction: title);
        var review = new PositionReview(title, null, null, null, true, true, [new(1, title)]);
        var role = Assert.IsType<PositionVerification>(input.Declaration.Verify(1, fact, raw, input, review, Guid.NewGuid(), true));

        Assert.Equal("2024", role.StartsOn);
        Assert.Equal("Atelier A", role.Organization);
        Assert.True(role.Matches("Alix Exemple", "declaration", [fact], raw, input.Passages, true));
        Assert.False(role.Matches("Alix Exemple", "declaration", [fact], raw, input.Passages, false));

        // A substring of a separate employer field is not sufficient, even in two answers.
        var shorter = fact with { Organisme = "Atelier" };
        var quoted = new RawFact(title, [new(1, title), new(2, "Atelier A")]);
        var partial = review with { Organisme = "Atelier", Preuves = quoted.Citations };
        Assert.Null(input.Declaration.Verify(1, shorter, [quoted], input, partial, Guid.NewGuid(), true));

        const string text = "Direction technique depuis mars 2023";
        var date = new CitedDate("mars 2023", "2023-03");
        input = input with { Passages = [text, "Atelier A"] };
        review = review with { Debut = date, Preuves = [new(1, text)] };
        var conflict = input.Declaration.Verify(1, fact with { Debut = date }, [new(title, [new(1, text)])],
            input, review, Guid.NewGuid(), true);

        Assert.NotNull(conflict);
        Assert.True(conflict.Conflict);
        Assert.Null(conflict.StartsOn);
    }

    private static HatvpDeclarationFields.Transfer Approval(HatvpSnapshot snapshot,
        params (string Locator, bool IncludeOrganization)[] rows) =>
        new(snapshot.Document.Sha256, "test-approval", new string('a', 64), rows.ToDictionary(
            row => row.Locator, row => new HatvpDeclarationFields.Row(row.IncludeOrganization, false)), []);

    private static Task<HatvpSnapshot> ReadManagementRowsAsync() => ReadAsync(Declaration(1, "DIA", "<neant>true</neant>", """
        <participationDirigeantDto><items>
          <items><nomSociete>Atelier A</nomSociete><activite>Direction technique</activite><dateDebut>2024</dateDebut></items>
          <items><nomSociete>Atelier A</nomSociete><activite>Direction technique</activite><dateDebut>2024</dateDebut></items>
          <items><activite>Direction de projet</activite><dateDebut>12/2024</dateDebut>
            <dateFin>après la mission</dateFin><conservee>false</conservee></items>
        </items></participationDirigeantDto>
        """));

    private static string Declaration(int version, string type, string section, string activities = "") => $"""
        <declaration>
          <uuid>0517ea1f-23bc-4ac7-a46a-92e961b54d93</uuid><declarationVersion>{version}</declarationVersion>
          <dateDepot>01/02/2025</dateDepot>
          {activities}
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
