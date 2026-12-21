using System.IO.Compression;
using System.Net;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class SenatObservationsTests
{
    [Theory]
    [InlineData(SenatConnector.ExportUrl, "A1234B", "export_sens.sql#L12 (sen:A1234B)", true)]
    [InlineData("https://example.test/roster.zip", "12345A", "export_sens.sql#L12 (sen:12345A)", false)]
    [InlineData(SenatConnector.ExportUrl, "12345A", "export_sens.sql#L12 (sen:12345B)", false)]
    [InlineData(SenatConnector.ExportUrl, "12345A", "export_sens.sql#sen:12345A", false)]
    [InlineData(SenatConnector.ExportUrl, "1234-A", "export_sens.sql#L12 (sen:1234-A)", false)]
    public void RegistrationRequiresTheIdentifiedRowFromTheOfficialEdition(string url, string id, string locator, bool official)
    {
        const string time = "2026-03-03T08:00:00Z";
        var document = new SourceDocument("roster", "Sénat", "Mandats", "roster", url, "Mandats",
            time, time, SenatConnector.SenatorsFile, SenatConnector.License, new string('a', 64));
        var actor = new SenatActor(id, "Camille", "Exemple", locator, null, null);
        var snapshot = SenatObservations.Map(new SenatSnapshot(document, [actor], [], [], [], 1, 0, 0));
        var mapped = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(official ? new PersonRegistration(SenatConnector.Source, id, IsPrimary: true) : null, mapped.OfficialId);
    }

    [Fact]
    public async Task MinisterialFunctionsRetainTheirOwnRecordsDatesAndProofs()
    {
        var export = """
            COPY sen (senmat, senprenomuse, sennomuse, sendespro) FROM stdin;
            99991F	Camille	Exemple	\N
            \.
            COPY elusen (eluid, senmat, eludatdeb, eludatfin, eludatelu, temvalcod) FROM stdin;
            1	99991F	2022-06-22	2024-06-09	2022-06-22	ANCIEN
            \.
            COPY bur (burcod) FROM stdin;
            AUCUNSEN
            \.
            COPY senbur (burcod) FROM stdin;
            AUCUNSEN
            \.
            COPY com (orgcod, evelib, typorgcod) FROM stdin;
            FICTIF	Commission fictive	COMMISSION
            \.
            COPY memcom (memcomid, orgcod, senmat, memcomtitsup, memcomdatdeb, memcomdatfin, temvalcod) FROM stdin;
            1	FICTIF	99991F	TITULAIRE	2022-06-22	2024-06-09	ANCIEN
            \.
            COPY foncom (foncomcod) FROM stdin;
            MEMBRECOM
            \.
            COPY fonmemcom (foncomcod) FROM stdin;
            MEMBRECOM
            \.
            COPY minind (minid, senmat, evelil, mindatdeb, minanndeb, mindatfin, minannfin, temvalcod, mindel) FROM stdin;
            101	99991F	Ministre déléguée auprès de la ministre de la culture, chargée du patrimoine	2022-01-03 00:00:00	\N	2022-05-04 00:00:00	\N	ANCIEN	O
            102	99991F	Ministre chargée des arts	2022-01-03 00:00:00	\N	2022-04-04 00:00:00	\N	ANCIEN	N
            103	99991F	Secrétaire d'État	\N	1981	\N	1982	ANCIEN	N
            104	99991F	Ministre de la culture	\N	\N	\N	\N	ACTIF	N
            \.

            """;
        using var provider = new ExportResponse(export);
        var raw = await new SenatConnector(provider, TimeProvider.System).ReadAsync(default, includeCanonicalDetails: true);
        var snapshot = SenatObservations.Map(raw);
        var offices = snapshot.WithParticipantProofs().OfType<PositionObservation>()
            .Where(position => position.PositionKind == "ministerial_office").ToDictionary(position => position.Evidence.SourceRecordId!);

        Assert.Equal(2, raw.Mandates.Count);
        Assert.Equal(4, offices.Count);
        Assert.Equal(raw.Received + 4, snapshot.Received);
        Assert.Equal(0, snapshot.Rejected);
        Assert.All(offices.Values, office =>
        {
            Assert.Equal("senat:person:99991F", office.PersonKey);
            Assert.Null(office.OrganizationKey);
            Assert.Contains("99991F", office.Evidence.WithdrawalAliases!);
            Assert.True(office.Evidence.IsPublic);
        });

        var first = offices["minind:101"];
        Assert.Equal("Ministre déléguée auprès de la ministre de la culture, chargée du patrimoine", first.Title);
        Assert.Equal("senat:position:minind:101:99991F", first.Evidence.ExternalId);
        Assert.Equal("export_sens.sql#L26 (minind:101)", first.Evidence.Locator);
        Assert.Equal(new DateOnly(2022, 1, 3), first.EffectiveFrom);
        Assert.Equal("day", first.EffectiveFromPrecision);
        Assert.Equal("2022-01-03 00:00:00", first.EffectiveFromRaw);
        Assert.Equal(new DateOnly(2022, 5, 4), first.EffectiveTo);
        Assert.Equal("day", first.EffectiveToPrecision);
        Assert.Equal("ended", first.TemporalStatus);
        Assert.Equal("ANCIEN", first.SourceStatus);
        Assert.Equal(first.EffectiveFrom, offices["minind:102"].EffectiveFrom);

        var historical = offices["minind:103"];
        Assert.Equal(new DateOnly(1981, 1, 1), historical.EffectiveFrom);
        Assert.Equal("year", historical.EffectiveFromPrecision);
        Assert.Equal("1981", historical.EffectiveFromRaw);
        Assert.Equal(new DateOnly(1982, 1, 1), historical.EffectiveTo);
        Assert.Equal("year", historical.EffectiveToPrecision);
        Assert.Equal("export_sens.sql#L28 (minind:103)", historical.Evidence.Locator);
        Assert.Equal("1982", historical.EffectiveToRaw);

        var active = offices["minind:104"];
        Assert.Null(active.EffectiveFrom);
        Assert.Null(active.EffectiveFromPrecision);
        Assert.Null(active.EffectiveTo);
        Assert.Null(active.EffectiveToPrecision);
        Assert.Equal("observed_current", active.TemporalStatus);
        Assert.Equal("ACTIF", active.SourceStatus);
    }

    private sealed class ExportResponse(string export) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var bytes = new MemoryStream();
            using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            using (var writer = new StreamWriter(archive.CreateEntry(SenatConnector.SenatorsFile).Open()))
                writer.Write(export);

            var content = new ByteArrayContent(bytes.ToArray());
            content.Headers.LastModified = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
