using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Demotrack.Canonical;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class ParliamentaryBirthDateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssemblyReadsBirthDateFromTheActorIncludingArchives(bool historical)
    {
        var legislature = historical ? "16" : "17";
        using var provider = new ExportResponse(Zip(
            ("json/acteur/PA999901.json", Actor("PA999901", "PM999901", "{\"dateNais\":\"1980-02-29\"}")),
            ("json/acteur/PA999902.json", Actor("PA999902", "PM999902", "{\"dateNais\":\"1981-05\"}")),
            ("json/acteur/PA999903.json", Actor("PA999903", "PM999903", "{\"dateNais\":42}")),
            ("json/acteur/PA999904.json", Actor("PA999904", "PM999904", "null")),
            ("json/organe/PO999901.json", """{"organe":{"uid":"PO999901","libelle":"Chambre fictive","codeType":"ASSEMBLEE"}}""")));
        var connector = new AssembleeConnector(provider, TimeProvider.System);
        var snapshot = historical ? await connector.ReadArchiveAsync(default) : await connector.ReadAsync(default);
        var mapped = AssembleeObservations.Map(snapshot, historical ? AssembleeConnector.ArchiveSource : AssembleeConnector.Source);
        var people = mapped.Observations.OfType<PersonObservation>().ToDictionary(person => person.SourceEntityId);

        Assert.Equal(4, people.Count);
        Assert.Equal(new PersonBirthDate(new DateOnly(1980, 2, 29), "day",
            "json/acteur/PA999901.json#$.acteur.etatCivil.infoNaissance.dateNais"), people["assemblee:person:PA999901"].BirthDate);
        Assert.Equal(new PersonBirthDate(new DateOnly(1981, 5, 1), "month",
            "json/acteur/PA999902.json#$.acteur.etatCivil.infoNaissance.dateNais"), people["assemblee:person:PA999902"].BirthDate);
        Assert.Equal(new AttestationOrigin(AssembleeConnector.Source, "PA999901", true), people["assemblee:person:PA999901"].BirthOrigin);
        Assert.Null(people["assemblee:person:PA999903"].BirthDate);
        Assert.Null(people["assemblee:person:PA999903"].BirthOrigin);
        Assert.Null(people["assemblee:person:PA999904"].BirthDate);
        Assert.DoesNotContain("BirthDate", JsonSerializer.Serialize(snapshot.Actors));

        string Actor(string id, string mandate, string birth) => $$$"""
            {"acteur":{
                "uid":{"#text":"{{{id}}}"},
                "etatCivil":{"ident":{"prenom":"Camille","nom":"Personnefictive"},"infoNaissance":{{{birth}}} },
                "mandats":{"mandat":{"legislature":"{{{legislature}}}","typeOrgane":"ASSEMBLEE",
                    "uid":"{{{mandate}}}","acteurRef":"{{{id}}}","organes":{"organeRef":"PO999901"},
                    "infosQualite":{"libQualite":"Membre"},"dateDebut":"2022-06-22","dateFin":"2024-06-09",
                    "collaborateurs":null}}
            }}
            """;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SenateReadsTheOptionalBirthDateFromTheSenatorRow(bool hasBirthDateColumn)
    {
        var senate = "COPY sen (senmat, senprenomuse, sennomuse, sendespro" +
            (hasBirthDateColumn ? ", sendatnai" : "") + ") FROM stdin;\n" +
            Row("99991F", "1979-04-03 00:00:00") + Row("99992F", "1982-02-30") + Row("99993F", @"\N") + "\\.\n";
        var mandates = """
            COPY elusen (eluid, senmat, eludatdeb, eludatfin, eludatelu, temvalcod) FROM stdin;
            1	99991F	2022-06-22	2024-06-09	2022-06-22	VALIDE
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
            1	FICTIF	99991F	TITULAIRE	2022-06-22	2024-06-09	VALIDE
            \.
            COPY foncom (foncomcod) FROM stdin;
            MEMBRECOM
            \.
            COPY fonmemcom (foncomcod) FROM stdin;
            MEMBRECOM
            \.

            """;
        using var provider = new ExportResponse(Zip((SenatConnector.SenatorsFile, senate + mandates)));
        var snapshot = await new SenatConnector(provider, TimeProvider.System).ReadAsync(default);
        var people = SenatObservations.Map(snapshot).Observations.OfType<PersonObservation>()
            .ToDictionary(person => person.SourceEntityId);

        Assert.Equal(3, people.Count);
        Assert.Equal(hasBirthDateColumn ? new PersonBirthDate(new DateOnly(1979, 4, 3), "day",
            "export_sens.sql#L2 (sen:99991F:sendatnai)") : null, people["senat:person:99991F"].BirthDate);
        Assert.Equal(hasBirthDateColumn ? new AttestationOrigin(SenatConnector.Source, "99991F", true) : null,
            people["senat:person:99991F"].BirthOrigin);
        Assert.Null(people["senat:person:99992F"].BirthDate);
        Assert.Null(people["senat:person:99993F"].BirthDate);
        Assert.DoesNotContain("BirthDate", JsonSerializer.Serialize(snapshot.Actors));

        string Row(string id, string date) => $"{id}\tCamille\tPersonnefictive\t\\N" +
            (hasBirthDateColumn ? $"\t{date}" : "") + "\n";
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
            content.Headers.LastModified = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }
}
