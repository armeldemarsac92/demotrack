using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using Xunit;

namespace Demotrack.Tests;

public sealed class MorbihanEnergiesCommitteeObservationsTests
{
    private const string Header =
        "COLL_NOM;COLL_SIRET;COLL_RATTACHEMENT_NOM;COLL_RATTACHEMENT_SIREN;MEMBRE_NOM;MEMBRE_PRENOM;" +
        "MEMBRE_DATNAISS;TYPE_ORGANE;DATE_DEBUT_MANDAT;DATE_FIN_MANDAT;FONCTION;DATE_DEBUT_FONCTION;DATE_FIN_FONCTION\n";
    private const string OpenRow =
        "Morbihan énergies;2.55601E+13;Val-de-Lune;;Pastrel;Morgan;08/06/1970;Comité syndical;06/07/2010;;" +
        "\"Délégué; suppléant\";07/08/2010;\n";
    private const string EndedRow =
        "Morbihan énergies;2.55601E+13;Bellecomète;123456789;Lumerec;Soline;21/11/1965;Comité syndical;" +
        "2003-01-02;2009-01-04;Déléguée;2003-01-03;2008-07-14\n";

    [Fact]
    public async Task MapsDocumentedCommitteeRolesAndKeepsKeysWhenAnEditionReordersAndCorrectsRows()
    {
        var originalExport = Encoding.UTF8.GetBytes("\ufeff" + Header + OpenRow + EndedRow);
        var revisedOpenRow = OpenRow.Replace("Val-de-Lune;;", "Val-de-Lune;123456789;", StringComparison.Ordinal)
            .Replace("\"Délégué; suppléant\";07/08/2010;\n",
                "Délégué suppléant;08/08/2010;22/04/2017\n", StringComparison.Ordinal);
        using var originalResponse = new ExportResponse(originalExport);
        using var revisedResponse = new ExportResponse(Encoding.UTF8.GetBytes(Header + EndedRow + revisedOpenRow));

        var original = await new MorbihanEnergiesCommitteeObservations(originalResponse, TimeProvider.System)
            .ReadAsync(CancellationToken.None);
        var revised = await new MorbihanEnergiesCommitteeObservations(revisedResponse, TimeProvider.System)
            .ReadAsync(CancellationToken.None);

        Assert.Equal(2, original.Received);
        Assert.Equal(0, original.Rejected);
        Assert.Equal(5, original.Observations.Count);
        Assert.Equal("csv-export-v2", original.Document.Version);
        Assert.Equal($"{original.Source}:{original.Document.Sha256}", original.Document.PublicKey);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(originalExport)), original.Document.Sha256);
        Assert.Equal(ExportResponse.LastModified, original.Document.ProviderUpdatedAt);
        var organization = Assert.Single(original.Observations.OfType<OrganizationObservation>());
        Assert.Equal("public_syndicate", organization.OrganizationKind);
        Assert.Equal("public", organization.Sector);
        Assert.Equal(["siren:255601106"], organization.RegistryIdentifiers);

        var person = Assert.Single(original.Observations.OfType<PersonObservation>(), row => row.GivenName == "Morgan");
        var revisedPerson = Assert.Single(revised.Observations.OfType<PersonObservation>(), row => row.GivenName == "Morgan");
        Assert.Equal("Pastrel", person.FamilyName);
        Assert.Equal(person.SourceEntityId, revisedPerson.SourceEntityId);
        Assert.Equal("csv:row:2", person.Evidence.Locator);
        Assert.Equal("csv:row:3", revisedPerson.Evidence.Locator);
        Assert.Equal(person.Evidence.CarryWithdrawal, revisedPerson.Evidence.CarryWithdrawal);

        var open = Assert.Single(original.Observations.OfType<PositionObservation>(), row => row.PersonKey == person.SourceEntityId);
        var corrected = Assert.Single(revised.Observations.OfType<PositionObservation>(), row => row.PersonKey == person.SourceEntityId);
        Assert.Equal("Délégué; suppléant", open.Title);
        Assert.Equal("documented_position", open.PositionKind);
        Assert.Equal("observed_current", open.TemporalStatus);
        Assert.Equal(new DateOnly(2010, 8, 7), open.EffectiveFrom);
        Assert.Null(open.EffectiveTo);
        Assert.Equal(open.Evidence.ExternalId, corrected.Evidence.ExternalId);
        Assert.Equal(open.Evidence.CarryWithdrawal, corrected.Evidence.CarryWithdrawal);
        Assert.Equal(corrected.Evidence.CarryWithdrawal, Assert.Single(corrected.Evidence.WithdrawalAliases!));
        Assert.Equal("Délégué suppléant", corrected.Title);
        Assert.Equal("ended", corrected.TemporalStatus);
        Assert.Equal(new DateOnly(2010, 8, 8), corrected.EffectiveFrom);
        Assert.Equal(new DateOnly(2017, 4, 22), corrected.EffectiveTo);

        var ended = Assert.Single(original.Observations.OfType<PositionObservation>(), row => row.TemporalStatus == "ended");
        Assert.Equal(new DateOnly(2003, 1, 3), ended.EffectiveFrom);
        Assert.Equal(new DateOnly(2008, 7, 14), ended.EffectiveTo);
        Assert.Equal("day", ended.EffectiveToPrecision);
        Assert.Equal("2008-07-14", ended.EffectiveToRaw);
        Assert.All(original.Observations.OfType<PositionObservation>(), row =>
        {
            Assert.Equal(organization.SourceEntityId, row.OrganizationKey);
            Assert.Null(row.Mandate);
            Assert.Null(row.EmployerPersonKey);
        });
    }

    [Theory]
    [InlineData(false, "ligne invalide")]
    [InlineData(true, "mandat ambigu")]
    public async Task RejectsAnEditionThatWouldReplaceAValidMandateWithAnAmbiguousOrMalformedRow(bool duplicate, string reason)
    {
        var invalid = duplicate
            ? OpenRow.Replace("07/08/2010", "08/08/2010", StringComparison.Ordinal)
            : EndedRow.Replace("2008-07-14", "31/02/2008", StringComparison.Ordinal);
        using var provider = new ExportResponse(Encoding.UTF8.GetBytes(Header + OpenRow + invalid));
        var source = new MorbihanEnergiesCommitteeObservations(provider, TimeProvider.System);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => source.ReadAsync(CancellationToken.None));

        Assert.Contains(reason, error.Message);
        Assert.Contains("ligne 3", error.Message);
    }

    private sealed class ExportResponse(byte[] export) : HttpMessageHandler, IHttpClientFactory
    {
        public static readonly DateTimeOffset LastModified = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(export);
            content.Headers.LastModified = LastModified;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
