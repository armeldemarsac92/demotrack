using System.IO.Compression;
using System.Net;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class AssembleeObservationsTests
{
    [Theory]
    [InlineData(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "PA1234567", "PA1234567", true)]
    [InlineData(AssembleeConnector.ArchiveSource, AssembleeConnector.ArchiveUrl, "PA1234567", "PA1234567", false)]
    [InlineData(AssembleeConnector.ArchiveSource, AssembleeConnector.ExportUrl, "PA1234567", "PA1234567", null)]
    [InlineData(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "PA1234567", "PA1234568", null)]
    [InlineData(AssembleeConnector.Source, AssembleeConnector.ExportUrl, "PAX", "PAX", null)]
    public void RegistrationRequiresTheIdentifiedRecordFromTheOfficialEdition(string source, string url, string id,
        string locatorId, bool? primary)
    {
        const string time = "2026-03-03T08:00:00Z";
        var document = new SourceDocument("roster", "Assemblée nationale", "Mandats", "roster", url, "Mandats",
            time, time, "amo.json.zip", "Licence ouverte", new string('a', 64));
        var locator = $"json/acteur/{locatorId}.json#$.acteur";
        var actor = new AssembleeActor(id, "Camille", "Exemple", locator + ".etatCivil.ident", null, null,
            "https://www.hatvp.fr/pages_nominatives/exemple-camille");
        var snapshot = AssembleeObservations.Map(new AssembleeSnapshot(document, [actor], [], [], [], 1, 0, 0, time), source);
        var mapped = Assert.Single(snapshot.Observations.OfType<PersonObservation>());
        Assert.Equal(primary is null ? null : new PersonRegistration(AssembleeConnector.Source, id, primary.Value,
            new FilingReference(HatvpConnector.Source, "https://www.hatvp.fr/pages_nominatives/exemple-camille",
                locator + ".uri_hatvp")), mapped.OfficialId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MinisterialOfficesAreImportedOnlyFromTheCanonicalArchive(bool historical, bool includeMinisterialOffices)
    {
        using var provider = new ExportResponse(Zip(
            ("json/acteur/PA999901.json", """
                {"acteur":{"uid":{"#text":"PA999901"},"etatCivil":{"ident":{"prenom":"Camille","nom":"Député"}},
                    "mandats":{"mandat":[
                        {"uid":"PM999901","acteurRef":"PA999901","legislature":"16","typeOrgane":"ASSEMBLEE",
                         "organes":{"organeRef":"PO999901"},"infosQualite":{"libQualite":"Député"},
                         "dateDebut":"2022-06-22","dateFin":"2024-06-09","collaborateurs":null},
                        {"uid":"PM999902","acteurRef":"PA999901","legislature":"17","typeOrgane":"ASSEMBLEE",
                         "organes":{"organeRef":"PO999901"},"infosQualite":{"libQualite":"Député"},
                         "dateDebut":"2024-07-08","collaborateurs":null}
                    ]}}}
                """),
            ("json/acteur/PA999902.json", """
                {"acteur":{"uid":{"#text":"PA999902"},"etatCivil":{"ident":{"prenom":"Camille","nom":"Ministre"},
                    "infoNaissance":{"dateNais":"1975-04-03"}},"mandats":{"mandat":[
                    {"uid":"PM999903","acteurRef":"PA999902","legislature":null,"typeOrgane":"MINISTERE","@xsi:type":"MandatSimple_Type",
                     "organes":{"organeRef":"PO999902"},"infosQualite":{"libQualite":"Ministre"},
                     "dateDebut":"2002-05-07","dateFin":"2004-03-30","datePublication":"2002-05-08"},
                    {"uid":"PM999904","acteurRef":"PA999902","legislature":null,"typeOrgane":"MINISTERE","@xsi:type":"MandatSimple_Type",
                     "organes":{"organeRef":"PO999903"},"infosQualite":{"libQualite":"Ministre"},"dateDebut":"2002-05-07","dateFin":"2004-03-30"},
                    {"uid":"PM999905","acteurRef":"PA999902","legislature":null,"typeOrgane":"MINISTERE","@xsi:type":"MandatSimple_Type",
                     "organes":{"organeRef":"PO999902"},"infosQualite":{"libQualite":"Ministre"},"dateDebut":"2025-01-03"},
                    {"uid":"PM999906","acteurRef":"PA999902","legislature":null,"typeOrgane":"MINISTERE","@xsi:type":"MandatMission_Type",
                     "organes":{"organeRef":"PO999904"},"infosQualite":{"libQualite":"En mission"},"dateDebut":"2024-01-01"},
                    {"uid":"PM999907","acteurRef":"PA999902","legislature":null,"typeOrgane":"GOUVERNEMENT","@xsi:type":"MandatSimple_Type",
                     "organes":{"organeRef":"PO999904"},"infosQualite":{"libQualite":"Membre"},"dateDebut":"2025-01-03"}
                ]}}}
                """),
            ("json/organe/PO999901.json", """{"organe":{"uid":"PO999901","libelle":"Chambre fictive","codeType":"ASSEMBLEE"}}"""),
            ("json/organe/PO999902.json", """{"organe":{"uid":"PO999902","libelle":"Ministère A","codeType":"MINISTERE"}}"""),
            ("json/organe/PO999903.json", """{"organe":{"uid":"PO999903","libelle":"Ministère B","codeType":"MINISTERE"}}""")));
        var connector = new AssembleeConnector(provider, TimeProvider.System);
        var raw = historical
            ? await connector.ReadArchiveAsync(default, includeMinisterialOffices)
            : await connector.ReadAsync(default);
        var mapped = AssembleeObservations.Map(raw, historical ? AssembleeConnector.ArchiveSource : AssembleeConnector.Source);
        var seat = Assert.Single(mapped.Observations.OfType<PositionObservation>(), position => position.PositionKind == "parliamentary_mandate");
        Assert.Equal(historical ? "PM999901" : "PM999902", seat.Evidence.SourceRecordId);
        Assert.Equal(7, raw.Received);
        Assert.Equal(includeMinisterialOffices ? 3 : 6, raw.Excluded);
        Assert.Equal(0, raw.Rejected);
        var offices = mapped.Observations.OfType<PositionObservation>().Where(position => position.PositionKind == "ministerial_office").ToArray();
        if (!includeMinisterialOffices)
        {
            Assert.Empty(offices);
            Assert.Single(mapped.Observations.OfType<PersonObservation>());
            return;
        }

        Assert.Equal(3, offices.Length);
        var minister = Assert.Single(mapped.Observations.OfType<PersonObservation>(), person => person.SourceEntityId == "assemblee:person:PA999902");
        Assert.Equal(new PersonRegistration(AssembleeConnector.Source, "PA999902", false), minister.OfficialId);
        Assert.Equal(new PersonBirthDate(new DateOnly(1975, 4, 3), "day",
            "json/acteur/PA999902.json#$.acteur.etatCivil.infoNaissance.dateNais"), minister.BirthDate);
        var ministry = Assert.Single(mapped.Observations.OfType<OrganizationObservation>(), organization => organization.SourceEntityId == "assemblee:org:PO999902");
        Assert.Equal("ministry", ministry.OrganizationKind);
        Assert.Equal("public", ministry.Sector);
        Assert.Equal(new RegisterEntry(AssembleeConnector.Source, "PO999902", false), ministry.OfficialId);
        Assert.All(offices, office => Assert.Equal(minister.SourceEntityId, office.PersonKey));
        var first = offices[0];
        Assert.Equal("PM999903", first.Evidence.SourceRecordId);
        Assert.Equal("assemblee:position:PM999903:PO999902:PA999902", first.Evidence.ExternalId);
        Assert.Equal(new[] { "assemblee:position:PM999903:PO999902" }, first.Evidence.WithdrawalAliases);
        Assert.Equal("official_record", first.Evidence.AssertionKind);
        Assert.Equal("json/acteur/PA999902.json#$.acteur.mandats.mandat[0]", first.Evidence.Locator);
        Assert.Equal(new DateOnly(2002, 5, 7), first.EffectiveFrom);
        Assert.Equal(new DateOnly(2004, 3, 30), first.EffectiveTo);
        Assert.Equal("day", first.EffectiveFromPrecision);
        Assert.Equal("day", first.EffectiveToPrecision);
        Assert.Equal(new DateOnly(2002, 5, 8), first.SourcePublishedOn);
        Assert.Equal(first.EffectiveFrom, offices[1].EffectiveFrom);
        Assert.Equal("assemblee:org:PO999903", offices[1].OrganizationKey);
        Assert.Equal(new DateOnly(2025, 1, 3), offices[2].EffectiveFrom);
        Assert.Null(offices[2].EffectiveTo);
        Assert.Null(offices[2].EffectiveToPrecision);
        Assert.Null(offices[2].SourcePublishedOn);
        Assert.Equal(AssembleeConnector.ArchiveUrl, mapped.Document.Url);
        Assert.EndsWith(":mandates-v4", mapped.Document.Version);
    }

    private static byte[] Zip(params (string Filename, string Content)[] files)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (filename, content) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(filename).Open());
                writer.Write(content);
            }
        }
        return bytes.ToArray();
    }

    private sealed class ExportResponse(byte[] archive) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(archive);
            content.Headers.LastModified = new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
