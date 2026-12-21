using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class RneRegionalCouncillorObservationsTests
{
    private const string ProfessionalColumns =
        "Code de la région;Libellé de la région;Code de la section départementale;Nom de l'élu;Prénom de l'élu;" +
        "Date de début du mandat;Libellé de la fonction;Date de début de la fonction";
    private const string Header = ProfessionalColumns + ";Date de naissance\n";

    [Fact]
    public async Task MapsRegionalMandatesAndExecutiveFunctionWithoutCollapsingHomonyms()
    {
        var export = Encoding.UTF8.GetBytes("\ufeff" + Header + """
            01;Guadeloupe;971;Durand;Camille;2021-07-02;Président du conseil régional;2023-02-14;1981-12-01
            01;Guadeloupe;971;Durand;Camille;2021-07-02;;;1985-01-02
            53;Bretagne;22;Le Gall;Alix;2021-07-01;Vice-présidente du conseil régional;;1980-04-04
            53;Bretagne;29;Exemple;Lou;;;;
            """);
        using var provider = new ExportResponse(export);
        var source = new RneRegionalCouncillorObservations(provider, TimeProvider.System);

        var snapshot = await source.ReadAsync(CancellationToken.None);

        Assert.Equal(4, snapshot.Received);
        Assert.Equal("csv-export-v3", snapshot.Document.Version);
        Assert.Equal($"{snapshot.Source}:{snapshot.Document.Sha256}", snapshot.Document.PublicKey);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(export)), snapshot.Document.Sha256);
        Assert.Equal(ExportResponse.LastModified, snapshot.Document.ProviderUpdatedAt);
        Assert.Equal(["insee:region:01", "insee:region:53"],
            snapshot.Observations.OfType<OrganizationObservation>().SelectMany(council => council.RegistryIdentifiers));
        var homonyms = snapshot.Observations.OfType<PersonObservation>().Where(person => person.GivenName == "Camille").ToArray();
        Assert.Equal(2, homonyms.Length);
        Assert.NotEqual(homonyms[0].SourceEntityId, homonyms[1].SourceEntityId);
        Assert.All(homonyms, row =>
        {
            Assert.Null(row.OfficialId);
            Assert.True(row.BirthOrigin is { Authority: "rne", IsOriginal: true });
            Assert.Equal($"{snapshot.Source}:person:{row.BirthOrigin.Reference}", row.SourceEntityId);
        });
        Assert.Equal("csv:row:2", homonyms[0].Evidence.Locator);
        Assert.Equal(new PersonBirthDate(new DateOnly(1981, 12, 1), "day", "csv:row:2:Date de naissance"),
            homonyms[0].BirthDate);
        Assert.Equal(new PersonBirthDate(new DateOnly(1985, 1, 2), "day", "csv:row:3:Date de naissance"),
            homonyms[1].BirthDate);
        Assert.Null(Assert.Single(snapshot.Observations.OfType<PersonObservation>(), person => person.GivenName == "Lou").BirthDate);
        Assert.Equal(DateOnly.FromDateTime(snapshot.Document.CollectedAt.UtcDateTime), homonyms[0].Evidence.ObservedOn);

        var positions = snapshot.Observations.OfType<PositionObservation>()
            .Where(position => position.PersonKey == homonyms[0].SourceEntityId).ToArray();
        var mandate = Assert.Single(positions, position => position.PositionKind == "elected_mandate");
        Assert.Equal("Conseiller régional", mandate.Title);
        Assert.Equal("observed_current", mandate.TemporalStatus);
        Assert.Equal(MandateBasis.Register, mandate.Mandate!.Basis);
        Assert.Equal(new DateOnly(2021, 7, 2), mandate.EffectiveFrom);
        Assert.Equal("day", mandate.EffectiveFromPrecision);
        var executive = Assert.Single(positions, position => position.PositionKind == "documented_position");
        Assert.Equal(new DateOnly(2023, 2, 14), executive.EffectiveFrom);
        Assert.Null(executive.Mandate);
        var undatedExecutive = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            position => position.Title == "Vice-présidente du conseil régional");
        Assert.Equal("observed_current", undatedExecutive.TemporalStatus);
        Assert.Null(undatedExecutive.EffectiveFrom);
        var undatedMandate = Assert.Single(snapshot.Observations.OfType<PositionObservation>(), position =>
            position.PositionKind == "elected_mandate" && position.EffectiveFrom is null);
        Assert.Null(undatedMandate.Mandate);
        Assert.Null(undatedMandate.EffectiveFromPrecision);
    }

    [Fact]
    public async Task KeepsIdentityAndMandateWhenBirthDateIsAddedOrCorrected()
    {
        const string row = "53;Bretagne;22;Exemple;Lou;2021-07-01;;";
        using var oldEdition = new ExportResponse(Encoding.UTF8.GetBytes(ProfessionalColumns + "\n" + row));
        using var datedEdition = new ExportResponse(Encoding.UTF8.GetBytes(Header + row + ";1980-04-04"));
        using var correctedEdition = new ExportResponse(Encoding.UTF8.GetBytes(Header + row + ";1980-04-05"));
        var old = await new RneRegionalCouncillorObservations(oldEdition, TimeProvider.System).ReadAsync(default);
        var dated = await new RneRegionalCouncillorObservations(datedEdition, TimeProvider.System).ReadAsync(default);
        var corrected = await new RneRegionalCouncillorObservations(correctedEdition, TimeProvider.System).ReadAsync(default);

        var oldPerson = Assert.Single(old.Observations.OfType<PersonObservation>());
        var datedPerson = Assert.Single(dated.Observations.OfType<PersonObservation>());
        var correctedPerson = Assert.Single(corrected.Observations.OfType<PersonObservation>());
        Assert.Null(oldPerson.BirthDate);
        Assert.Equal(new DateOnly(1980, 4, 4), datedPerson.BirthDate?.Value);
        Assert.Equal(new DateOnly(1980, 4, 5), correctedPerson.BirthDate?.Value);
        Assert.Equal(oldPerson.SourceEntityId, datedPerson.SourceEntityId);
        Assert.Equal(oldPerson.SourceEntityId, correctedPerson.SourceEntityId);
        Assert.Equal(oldPerson.Evidence.CarryWithdrawal, correctedPerson.Evidence.CarryWithdrawal);
        Assert.Equal(Assert.Single(old.Observations.OfType<PositionObservation>()).Evidence.ExternalId,
            Assert.Single(corrected.Observations.OfType<PositionObservation>()).Evidence.ExternalId);
    }

    [Theory]
    [InlineData("1980")]
    [InlineData("1980-02-30")]
    [InlineData("04/05/1980")]
    public async Task OmitsAnUnrecognizedBirthDateWhileKeepingTheMandate(string birthDate)
    {
        using var provider = new ExportResponse(Encoding.UTF8.GetBytes(Header +
            "53;Bretagne;22;Exemple;Lou;2021-07-01;;;" + birthDate));
        var snapshot = await new RneRegionalCouncillorObservations(provider, TimeProvider.System).ReadAsync(default);

        Assert.Null(Assert.Single(snapshot.Observations.OfType<PersonObservation>()).BirthDate);
        Assert.Single(snapshot.Observations.OfType<PositionObservation>());
    }

    [Fact]
    public async Task RejectsAmbiguousBirthDateColumns()
    {
        using var provider = new ExportResponse(Encoding.UTF8.GetBytes(ProfessionalColumns +
            ";Date de naissance;Date de naissance\n53;Bretagne;22;Exemple;Lou;2021-07-01;;;1980-04-04;1980-04-05"));
        var source = new RneRegionalCouncillorObservations(provider, TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(default));
    }

    [Fact]
    public async Task MapsFutureMandateAndExecutiveFunctionAsPlanned()
    {
        var export = Encoding.UTF8.GetBytes(Header +
            "53;Bretagne;22;Le Gall;Alix;2028-07-01;Président du conseil régional;2028-07-02;1980-04-04");
        using var provider = new ExportResponse(export);
        var source = new RneRegionalCouncillorObservations(provider,
            new CollectionClock(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero)));

        var snapshot = await source.ReadAsync(CancellationToken.None);

        var mandate = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            row => row.PositionKind == "elected_mandate");
        Assert.Equal("planned", mandate.TemporalStatus);
        Assert.Null(mandate.Mandate);
        var executive = Assert.Single(snapshot.Observations.OfType<PositionObservation>(),
            row => row.PositionKind == "documented_position");
        Assert.Equal("planned", executive.TemporalStatus);
        Assert.Equal(new DateOnly(2028, 7, 2), executive.EffectiveFrom);
        Assert.Equal("day", executive.EffectiveFromPrecision);
    }

    [Fact]
    public async Task KeepsWithdrawalKeysWhenIndistinguishableRowsAreReordered()
    {
        const string mandate = "01;Guadeloupe;971;Durand;Camille;2021-07-02;";
        const string withFunction = mandate + "Président du conseil régional;2023-02-14;1981-12-01\n";
        const string withoutFunction = mandate + ";;1985-01-02\n";
        using var firstEdition = new ExportResponse(Encoding.UTF8.GetBytes(Header + withFunction + withoutFunction));
        using var secondEdition = new ExportResponse(Encoding.UTF8.GetBytes(Header + withoutFunction + withFunction));
        var first = await new RneRegionalCouncillorObservations(firstEdition, TimeProvider.System).ReadAsync(CancellationToken.None);
        var second = await new RneRegionalCouncillorObservations(secondEdition, TimeProvider.System).ReadAsync(CancellationToken.None);

        var firstRows = first.Observations.Where(observation => observation is PersonObservation or PositionObservation).ToArray();
        var secondRows = second.Observations.Where(observation => observation is PersonObservation or PositionObservation).ToArray();
        Assert.Equal(5, firstRows.Length);
        Assert.Equal(5, secondRows.Length);
        Assert.Equal(5, firstRows.Select(observation => observation.Evidence.ExternalId).Distinct().Count());
        Assert.Equal(5, secondRows.Select(observation => observation.Evidence.ExternalId).Distinct().Count());
        Assert.Equal(
            Assert.Single(firstRows.Select(observation => observation.Evidence.SourceRecordId).Distinct()),
            Assert.Single(secondRows.Select(observation => observation.Evidence.SourceRecordId).Distinct()));

        var firstPerson = Assert.Single(firstRows.OfType<PersonObservation>().Select(WithdrawalKey).Distinct());
        var firstMandate = Assert.Single(firstRows.OfType<PositionObservation>()
            .Where(position => position.PositionKind == "elected_mandate").Select(WithdrawalKey).Distinct());
        var firstExecutive = Assert.Single(firstRows.OfType<PositionObservation>(),
            position => position.PositionKind == "documented_position");
        var secondExecutive = Assert.Single(secondRows.OfType<PositionObservation>(),
            position => position.PositionKind == "documented_position");
        Assert.NotEqual(firstExecutive.Evidence.ExternalId, secondExecutive.Evidence.ExternalId);
        Assert.Equal(firstPerson, Assert.Single(secondRows.OfType<PersonObservation>().Select(WithdrawalKey).Distinct()));
        Assert.Equal(firstMandate, Assert.Single(secondRows.OfType<PositionObservation>()
            .Where(position => position.PositionKind == "elected_mandate").Select(WithdrawalKey).Distinct()));
        Assert.Equal(WithdrawalKey(firstExecutive), WithdrawalKey(secondExecutive));
        var keys = new[] { firstPerson, firstMandate, WithdrawalKey(firstExecutive) };
        Assert.Equal(3, keys.Distinct().Count());
        Assert.All(keys, key =>
        {
            Assert.StartsWith(RneRegionalCouncillorObservations.Source + ":row:", key);
        });

        static string WithdrawalKey(Observation observation) =>
            Assert.IsType<string>(observation.Evidence.CarryWithdrawal);
    }

    [Fact]
    public async Task RejectsAFunctionWithAnInvalidDate()
    {
        var export = Encoding.UTF8.GetBytes(Header +
            "53;Bretagne;22;Le Gall;Alix;2021-07-01;Président du conseil régional;2021-02-30;1980-04-04");
        using var provider = new ExportResponse(export);
        var source = new RneRegionalCouncillorObservations(provider, TimeProvider.System);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(CancellationToken.None));
    }

    private sealed class CollectionClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ExportResponse(byte[] export) : HttpMessageHandler, IHttpClientFactory
    {
        public static readonly DateTimeOffset LastModified = new(2026, 11, 20, 10, 46, 19, TimeSpan.Zero);
        private static readonly Uri DownloadUrl = new("https://static.data.gouv.fr/resources/regional-councillors.csv");

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri == DownloadUrl)
            {
                var content = new ByteArrayContent(export);
                content.Headers.LastModified = LastModified;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }

            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = DownloadUrl;
            return Task.FromResult(redirect);
        }
    }
}
