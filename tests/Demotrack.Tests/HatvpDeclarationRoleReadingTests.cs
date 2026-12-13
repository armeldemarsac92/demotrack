using System.Net;
using System.Text;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class HatvpDeclarationRoleReadingTests
{
    private const string Fingerprint = "abcdef0000000000000000000000000000000000000000000000000000000000";
    private const string Target = "/declarations/declaration[1]/activProfCinqDerniereDto/items[1]/items[2]";
    private const string Unrelated = "/declarations/declaration[1]/activProfCinqDerniereDto/items[1]/items[3]";
    private const string DuplicateFirst = "/declarations/declaration[1]/activProfCinqDerniereDto/items[1]/items[4]";
    private const string DuplicateSecond = "/declarations/declaration[1]/activProfCinqDerniereDto/items[1]/items[5]";
    private const string DateEvidence = Target + "/description";

    private static readonly HatvpDate ExplicitStart = new("01/06/2018", "2018-06-01", "day",
        new DateTime(2018, 6, 1), new DateTime(2018, 6, 1).AddDays(1).AddTicks(-1));

    [Fact]
    public async Task SplitUsesRoleEvidenceAndKeepsHistoricalWithdrawalsOnItsOwnRow()
    {
        var export = await ReadExportAsync();
        var baseline = Map(export);
        var old = Assert.Single(Positions(baseline, Target));
        Assert.Equal("declarations.xml:v4", baseline.Document.Version);
        Assert.True(old.DeclaredRetained);
        Assert.Equal("year", old.EffectiveFromPrecision);
        var historicalAlias = Assert.Single(old.Evidence.WithdrawalKeys!, key =>
            key.Scope == "observation" && key.Key.StartsWith("hatvp:position:", StringComparison.Ordinal));

        var dated = new HatvpDeclarationRoleReading("Directrice", "Atelier Alpha", ExplicitStart,
            References: [DateEvidence]);
        var undated = new HatvpDeclarationRoleReading("Conseillère", "Bureau Beta");
        var approved = Map(export, [dated, undated]);
        var replay = Map(export, [undated, dated]);
        Assert.Equal($"declarations.xml:v5:{Fingerprint}", approved.Document.Version);
        Assert.Equal(baseline.Document with { Version = approved.Document.Version }, approved.Document);
        Assert.Equal(approved.Document, replay.Document);
        Assert.Equal(Payload(approved.Observations), Payload(replay.Observations));
        Assert.Equal(Payload(Unchanged(baseline)), Payload(Unchanged(approved)));

        var components = Positions(approved, Target);
        Assert.Equal(2, components.Length);
        var director = Assert.Single(components, position => position.Title == "Directrice");
        Assert.Equal(new DateOnly(2018, 6, 1), director.EffectiveFrom);
        Assert.Equal("day", director.EffectiveFromPrecision);
        Assert.Equal("01/06/2018", director.EffectiveFromRaw);
        Assert.Equal([DateEvidence], director.Evidence.References);
        var counsel = Assert.Single(components, position => position.Title == "Conseillère");
        Assert.Null(counsel.EffectiveFrom);
        var unrelated = Assert.Single(Positions(approved, Unrelated));
        Assert.NotEqual(unrelated.Evidence.ExternalId, counsel.Evidence.ExternalId);
        Assert.All(components, position =>
        {
            Assert.Null(position.EffectiveTo);
            Assert.Null(position.DeclaredRetained);
            Assert.Equal(old.Evidence.SourceRecordId, position.Evidence.SourceRecordId);
        });
        Assert.Equal(components, Affected(approved, new("observation", old.Evidence.ExternalId)));
        Assert.Equal(components, Affected(approved, historicalAlias));
        Assert.Equal([unrelated], Affected(approved, new("observation", unrelated.Evidence.ExternalId)));
    }

    [Fact]
    public async Task SingleRoleKeepsItsIdAndInheritsStructuredFieldsWithoutAnOverride()
    {
        var export = await ReadExportAsync();
        var old = Assert.Single(Positions(Map(export), Target));
        var same = new HatvpDeclarationRoleReading(old.Title, "Atelier Alpha", References: [DateEvidence]);
        var corroborating = same with { References = [Target + "/employeur", DateEvidence] };
        var approved = Map(export, [same, corroborating]);
        var replacement = Assert.Single(Positions(approved, Target));
        Assert.Equal(Payload(approved.Observations), Payload(Map(export, [corroborating, same]).Observations));
        Assert.Equal([DateEvidence, Target + "/employeur"], replacement.Evidence.References);
        Assert.Equal(old.Evidence.ExternalId, replacement.Evidence.ExternalId);
        Assert.Equal(old.EffectiveFrom, replacement.EffectiveFrom);
        Assert.Equal(old.EffectiveTo, replacement.EffectiveTo);
        Assert.True(replacement.DeclaredRetained);

        var changed = Assert.Single(Positions(Map(export, [same with { StartsAt = ExplicitStart, DeclaredRetained = false }]), Target));
        Assert.Equal(new DateOnly(2018, 6, 1), changed.EffectiveFrom);
        Assert.Equal(old.EffectiveTo, changed.EffectiveTo);
        Assert.False(changed.DeclaredRetained);
    }

    [Fact]
    public async Task ApprovedEmptyResultRemovesOnlyTheTargetRole()
    {
        var export = await ReadExportAsync();
        var baseline = Map(export);
        var approved = Map(export, []);
        Assert.Equal($"declarations.xml:v5:{Fingerprint}", approved.Document.Version);
        Assert.Empty(Positions(approved, Target));
        Assert.Equal(Payload(Unchanged(baseline)), Payload(Unchanged(approved)));
        Assert.Equal("declarations.xml:v4", HatvpObservations.BuildSnapshot(export, CancellationToken.None,
            readingFingerprint: Fingerprint).Document.Version);
    }

    [Fact]
    public void EmptyProviderReadingRequiresExplicitRowAuthorization()
    {
        const string response = """
            {"status":"completed","output":[{"type":"message","role":"assistant","status":"completed","content":[
                {"type":"output_text","text":"{\"rows\":[{\"token\":\"r1\",\"roles\":[]}]}"}
            ]}]}
            """;
        var row = new HatvpDeclarationReading.Row("r1", "professional", new HatvpField("Juriste", DateEvidence),
            null, Target);

        Assert.Throws<InvalidDataException>(() => HatvpDeclarationReading.Read(response, [row]));
        var readings = HatvpDeclarationReading.Read(response, [row with { AllowEmpty = true }]);
        Assert.Empty(readings[Target]);
    }

    [Fact]
    public async Task RowsSharingTheirV4IdKeepIndependentApprovedEvidence()
    {
        var export = await ReadExportAsync();
        var baseline = Map(export);
        var old = Assert.Single(Positions(baseline, DuplicateFirst));
        Assert.Empty(Positions(baseline, DuplicateSecond));
        var role = new HatvpDeclarationRoleReading("Chargée de formation", "Atelier des métiers");
        var approved = HatvpObservations.BuildSnapshot(export, CancellationToken.None,
            new Dictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>
            {
                [DuplicateFirst] = [role with { References = [DuplicateFirst + "/description"] }],
                [DuplicateSecond] = [role with { References = [DuplicateSecond + "/description"] }]
            }, Fingerprint, export.Document.Sha256);

        var first = Assert.Single(Positions(approved, DuplicateFirst));
        var second = Assert.Single(Positions(approved, DuplicateSecond));
        Assert.NotEqual(first.Evidence.ExternalId, second.Evidence.ExternalId);
        Assert.Equal([DuplicateFirst + "/description"], first.Evidence.References);
        Assert.Equal([DuplicateSecond + "/description"], second.Evidence.References);
        Assert.Equal([first, second], Affected(approved, new("observation", old.Evidence.ExternalId)));
        Assert.Equal([first], Affected(approved, new("observation", first.Evidence.ExternalId)));
    }

    [Fact]
    public async Task ApprovalRequiresTheExactExportAndAnUnambiguousXmlActivity()
    {
        var export = await ReadExportAsync();
        var readings = new Dictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>> { [Target] = [] };
        Assert.Throws<ArgumentNullException>("approvedExportSha256", () =>
            HatvpObservations.BuildSnapshot(export, CancellationToken.None, readings, Fingerprint));
        Assert.Throws<ArgumentException>("approvedExportSha256", () =>
            HatvpObservations.BuildSnapshot(export, CancellationToken.None, readings, Fingerprint, new string('0', 64)));
        Assert.Throws<ArgumentException>("readingFingerprint", () =>
            HatvpObservations.BuildSnapshot(export, CancellationToken.None, readings, Fingerprint.ToUpperInvariant(), export.Document.Sha256));
        var unknown = new Dictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>(StringComparer.OrdinalIgnoreCase)
            { [Target.ToUpperInvariant()] = [] };
        Assert.Throws<ArgumentException>("readings", () =>
            HatvpObservations.BuildSnapshot(export, CancellationToken.None, unknown, Fingerprint, export.Document.Sha256));

        var declaration = Assert.Single(export.Declarations);
        var duplicated = export with { Declarations = [declaration with { Activities = [..declaration.Activities, declaration.Activities[1]] }] };
        Assert.Throws<ArgumentException>("snapshot", () => HatvpObservations.BuildSnapshot(duplicated, CancellationToken.None));
        Assert.Throws<ArgumentException>("snapshot", () =>
            HatvpObservations.BuildSnapshot(duplicated, CancellationToken.None, readings, Fingerprint, export.Document.Sha256));
    }

    private static ObservationSnapshot Map(HatvpSnapshot export, IReadOnlyList<HatvpDeclarationRoleReading>? readings = null) =>
        readings is null ? HatvpObservations.BuildSnapshot(export, CancellationToken.None) :
            HatvpObservations.BuildSnapshot(export, CancellationToken.None,
                new Dictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>> { [Target] = readings }, Fingerprint, export.Document.Sha256);

    private static PositionObservation[] Positions(ObservationSnapshot snapshot, string locator) =>
        snapshot.Observations.OfType<PositionObservation>().Where(position => position.Evidence.Locator == locator).ToArray();

    private static IEnumerable<Observation> Unchanged(ObservationSnapshot snapshot) =>
        snapshot.Observations.Where(observation => observation.Evidence.Locator != Target && observation is not OrganizationObservation);

    private static string[] Payload(IEnumerable<Observation> observations) =>
        observations.Select(observation => JsonSerializer.Serialize(observation, observation.GetType())).ToArray();

    private static Observation[] Affected(ObservationSnapshot snapshot, ObservationWithdrawalKey key) =>
        snapshot.Observations.Where(observation => observation.Evidence.ExternalId == key.Key ||
            observation.Evidence.SourceRecordId == key.Key || observation.Evidence.WithdrawalKeys!.Contains(key)).ToArray();

    private static Task<HatvpSnapshot> ReadExportAsync() =>
        new HatvpConnector(new ExportFactory(), TimeProvider.System).ReadAsync(CancellationToken.None);

    private sealed class ExportFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ExportHandler());
    }

    private sealed class ExportHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    <declarations><declaration>
                    <uuid>0517ea1f-23bc-4ac7-a46a-92e961b54d93</uuid><declarationVersion>2</declarationVersion>
                    <dateDepot>01/02/2025</dateDepot>
                    <general><typeDeclaration><id>DIA</id></typeDeclaration>
                    <declarant><prenom>Alice</prenom><nom>Exemple</nom></declarant>
                    <qualiteDeclarant>Élue métropolitaine</qualiteDeclarant><dateDebutMandat>05/01/2025</dateDebutMandat>
                    <qualiteMandat><labelOrgane>EPCI</labelOrgane></qualiteMandat>
                    <organe><labelOrgane>Métropole de l’Ouest</labelOrgane></organe></general>
                    <participationFinanciereDto><items><items><nomSociete>Atelier financier</nomSociete>
                    <capitalDetenu>12,5</capitalDetenu></items></items></participationFinanciereDto>
                    <activProfCinqDerniereDto><items>
                    <items><employeur>Maison Gamma</employeur><description>Juriste</description></items>
                    <items><employeur>Atelier Alpha</employeur><description>Directrice (01/06/2018) et conseillère au Bureau Beta</description>
                    <dateDebut>2014</dateDebut><dateFin>2019</dateFin><conservee>true</conservee></items>
                    <items><employeur>Bureau Beta</employeur><description>Conseillère</description></items>
                    <items><employeur>Atelier des métiers</employeur><description>{new string('a', 181)}</description></items>
                    <items><employeur>Atelier des métiers</employeur><description>{new string('b', 181)}</description></items>
                    </items></activProfCinqDerniereDto>
                    </declaration></declarations>
                    """, Encoding.UTF8, "application/xml")
            });
    }
}
