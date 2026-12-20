using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net.Http.Json;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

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
        Assert.Equal("csv-export-v3", original.Document.Version);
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

    [PostgreSqlFact]
    public Task CommitteeCorrectionPreservesDistinctMandateAndFunctionDatesAndHonorsDocumentWithdrawal() => WithDatabase(async (data, db) =>
    {
        const string mandateOnly = "Morbihan énergies;2.55601E+13;Val-de-Lune;;Pastrel;Morgan;;Comité syndical;01/01/2021;31/12/2025;Délégué;01/02/2022;\n";
        var clock = new TestClock(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        var store = new SnapshotStore(data);
        var projection = new IdentityProjection(data);
        using var export = new ExportResponse(Encoding.UTF8.GetBytes(Header + mandateOnly + EndedRow), clock.Now);
        var snapshot = await new MorbihanEnergiesCommitteeObservations(export, clock).ReadAsync(default);
        await PublishAsync(snapshot);
        var person = await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.published_identity WHERE kind = 'person' AND display_name = 'Morgan Pastrel'");
        var other = await db.QuerySingleAsync<Guid>("SELECT entity_id FROM read_model.published_identity WHERE kind = 'person' AND display_name = 'Soline Lumerec'");
        await using var api = await StartApiAsync(data);
        using var client = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };

        var originalPosition = await PositionAsync(person);
        Assert.Equal("ended", originalPosition.GetProperty("temporalStatus").GetString());
        Assert.Equal(JsonValueKind.Null, originalPosition.GetProperty("effectiveTo").ValueKind);
        AssertPeriod(originalPosition.GetProperty("mandatePeriod"), "2021-01-01", "2025-12-31", "01/01/2021", "31/12/2025", "csv:row:2", "MANDAT");
        AssertPeriod(originalPosition.GetProperty("functionPeriod"), "2022-02-01", null, "01/02/2022", null, "csv:row:2", "FONCTION");
        var ended = await PositionAsync(other);
        AssertPeriod(ended.GetProperty("mandatePeriod"), "2003-01-02", "2009-01-04", "2003-01-02", "2009-01-04", "csv:row:3", "MANDAT");
        AssertPeriod(ended.GetProperty("functionPeriod"), "2003-01-03", "2008-07-14", "2003-01-03", "2008-07-14", "csv:row:3", "FONCTION");

        clock.Now = clock.Now.AddDays(1);
        using var changedExport = new ExportResponse(Encoding.UTF8.GetBytes(Header + EndedRow + mandateOnly.Replace("31/12/2025", "30/06/2025")), clock.Now);
        var correction = await new MorbihanEnergiesCommitteeObservations(changedExport, clock).ReadAsync(default);
        await PublishAsync(correction);
        var corrected = await PositionAsync(person);
        Assert.Equal("ended", corrected.GetProperty("temporalStatus").GetString());
        Assert.Null(corrected.GetProperty("effectiveTo").GetString());
        AssertPeriod(corrected.GetProperty("mandatePeriod"), "2021-01-01", "2025-06-30", "01/01/2021", "30/06/2025", "csv:row:3", "MANDAT");
        AssertPeriod(corrected.GetProperty("functionPeriod"), "2022-02-01", null, "01/02/2022", null, "csv:row:3", "FONCTION");
        Assert.Equal(("2025-06-30", "30/06/2025", "day", "csv:row:3:DATE_FIN_MANDAT"),
            await db.QuerySingleAsync<(string, string, string, string)>("""
                SELECT m.ends_on::text, m.end_raw, m.end_precision, m.end_locator
                FROM ingestion.mandate_period m JOIN read_model.position p USING (observation_id)
                WHERE p.person_id = @person
                """, new { person }));

        var profile = await client.GetFromJsonAsync<JsonElement>($"/api/persons/{person}");
        var profilePosition = Assert.Single(profile.GetProperty("positions").EnumerateArray());
        AssertPeriodsMatch(corrected, profilePosition);
        AssertPeriodsMatch(corrected, Assert.Single(profilePosition.GetProperty("sources").EnumerateArray()));
        var proofUrl = $"/api/canonical/sources/{corrected.GetProperty("sourceReference").GetString()}";
        AssertPeriodsMatch(corrected, await client.GetFromJsonAsync<JsonElement>(proofUrl));
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/canonical/graph/{person}/neighbors?limit=20");
        var edge = Assert.Single(graph.GetProperty("items").EnumerateArray());
        var edgeId = edge.GetProperty("edgeId").GetInt64();
        var graphProofUrl = $"/api/canonical/graph/edges/{edgeId}/evidence?rootId={person}";
        var graphProof = await client.GetFromJsonAsync<JsonElement>(graphProofUrl);
        AssertPeriodsMatch(corrected, graphProof.GetProperty("proof"));

        clock.Now = clock.Now.AddDays(1);
        Assert.Equal("unchanged", (await store.AcceptAsync(await new MorbihanEnergiesCommitteeObservations(changedExport, clock).ReadAsync(default), default)).Outcome);
        await projection.RebuildAsync(snapshot.Source, default);
        AssertPeriodsMatch(corrected, await PositionAsync(person));
        Assert.Equal(2, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ingestion.batch"));
        await store.WithdrawAsync(snapshot.Source, "document", correction.Document.PublicKey!, default);
        await projection.RebuildAsync(snapshot.Source, default);
        Assert.Equal("withdrawn", (await store.AcceptAsync(correction, default)).Outcome);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(proofUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(graphProofUrl)).StatusCode);
        Assert.Equal(0, await db.ExecuteScalarAsync<int>("""
            SELECT count(*) FROM read_model.position p JOIN ingestion.mandate_period m USING (observation_id)
            WHERE m.ends_on = DATE '2025-06-30'
            """));

        async Task PublishAsync(ObservationSnapshot input)
        {
            var accepted = await store.AcceptAsync(input, default);
            Assert.Equal("accepted", accepted.Outcome);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, input.Source, accepted.Revision), default);
        }

        async Task<JsonElement> PositionAsync(Guid id) => Assert.Single((await client.GetFromJsonAsync<JsonElement>(
            $"/api/canonical/entities/{id}/positions?limit=20")).GetProperty("items").EnumerateArray());
    });

    private static void AssertPeriod(JsonElement period, string starts, string? ends, string rawStart, string? rawEnd, string locator, string column)
    {
        Assert.Equal(starts, period.GetProperty("startsOn").GetString());
        Assert.Equal(ends, period.GetProperty("endsOn").GetString());
        Assert.Equal(rawStart, period.GetProperty("startRaw").GetString());
        Assert.Equal(rawEnd, period.GetProperty("endRaw").GetString());
        Assert.Equal("day", period.GetProperty("startPrecision").GetString());
        Assert.Equal(ends is null ? null : "day", period.GetProperty("endPrecision").GetString());
        Assert.Equal($"{locator}:DATE_DEBUT_{column}", period.GetProperty("startLocator").GetString());
        Assert.Equal($"{locator}:DATE_FIN_{column}", period.GetProperty("endLocator").GetString());
    }

    private static void AssertPeriodsMatch(JsonElement expected, JsonElement actual)
    {
        Assert.True(JsonElement.DeepEquals(expected.GetProperty("mandatePeriod"), actual.GetProperty("mandatePeriod")));
        Assert.True(JsonElement.DeepEquals(expected.GetProperty("functionPeriod"), actual.GetProperty("functionPeriod")));
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ExportResponse(byte[] export, DateTimeOffset? updated = null) : HttpMessageHandler, IHttpClientFactory
    {
        public static readonly DateTimeOffset LastModified = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(export);
            content.Headers.LastModified = updated ?? LastModified;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
