using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class RecusalConnectorTests
{
    private const string Archive = "Freemium_jorf_global_20261108-140000.tar.gz";
    private const string Export = "https://static.data.gouv.fr/resources/registre-de-prevention-des-conflits-d-interets/registre.xml";
    private const string Legifrance = "https://www.legifrance.gouv.fr";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    private static readonly Decree Unseeded = new("2025-1160", "2025-12-05", "2025-12-06", "PRMX2533535D",
        "JORFTEXT000052993290", "JORFARTI000052993294",
        "Le ministre des petites et moyennes entreprises, du commerce, de l'artisanat, du tourisme et du pouvoir d'achat",
        "ne connaît pas des actes de toute nature relatifs : - aux sociétés du groupe Auchan ; " +
        "- spécifiquement aux personnes, physiques ou morales, qu'il a eues pour clientes dans le cadre de son activité de conseil en stratégie d'entreprise durant les cinq années précédant sa nomination au sein du Gouvernement.",
        Qualifier: " du ministre des petites et moyennes entreprises, du commerce, de l'artisanat, du tourisme et du pouvoir d'achat à l'égard de ces entités",
        CidLink: true, LaterVersion: "2026-05-15");

    [Fact]
    public async Task DiscoversPreviouslySelectedMeasuresAndAnUnseededOriginalFromOneStock()
    {
        Decree[] decrees =
        [
            new("2025-1039", "2025-10-31", "2025-11-01", "EAEX2530197D", "JORFTEXT000052473212", "JORFARTI000052473216",
                "Le ministre de l'Europe et des affaires étrangères",
                "ne connaît pas des actes de toute nature relatifs spécifiquement au groupe Uber ou à la société eXplain."),
            new("2025-1042", "2025-10-31", "2025-11-01", "ESRX2530193D", "JORFTEXT000052473424", "JORFARTI000052473428",
                "Le ministre de l'enseignement supérieur, de la recherche et de l'espace",
                "ne connaît pas des actes de toute nature relatifs à la société CNES Participations."),
            new("2026-165", "2026-03-04", "2026-03-06", "TRAX2604840D", "JORFTEXT000053626013", "JORFARTI000053626017",
                "Le ministre des transports",
                "ne connaît pas de toute décision concernant directement l'association « Avenir Transports ».",
                Qualifier: " du ministre des transports à l'égard de cette association"),
            new("2025-475", "2025-05-28", "2025-05-30", "MENX2515505D", "JORFTEXT000051672401", "JORFARTI000051672405",
                "Le ministre auprès de la ministre d'État, ministre de l'éducation nationale, de l'enseignement supérieur et de la recherche, chargé de l'enseignement supérieur et de la recherche",
                "ne connaît pas des actes de toute nature relatifs à la société CNES Participations.",
                Basis: "2-2", Recipient: "la ministre d'État, ministre de l'éducation nationale, de l'enseignement supérieur et de la recherche"),
            new("2025-543", "2025-06-16", "2025-06-17", "TSSX2516514D", "JORFTEXT000051745498", "JORFARTI000051745501",
                "La ministre auprès de la ministre du travail, de la santé, des solidarités et des familles, chargée du travail et de l'emploi",
                "ne connaît pas des actes de toute nature relatifs à la société Unibail-Rodamco-Westfield.",
                Basis: "2-2", Recipient: "la ministre du travail, de la santé, des solidarités et des familles", Comma: true),
            new("2025-1104", "2025-11-21", "2025-11-22", "TECX2531867D", "JORFTEXT000052820347", "JORFARTI000052820350",
                "La ministre déléguée auprès de la ministre de la transition écologique, de la biodiversité et des négociations internationales sur le climat et la nature, chargée de la mer et de la pêche",
                "ne connaît pas des actes de toute nature relatifs : - au Yacht Club de France ; - à l'Institut français de la mer ; - à l'Académie de marine.",
                Basis: "2-2", Recipient: "la ministre de la transition écologique, de la biodiversité et des négociations internationales sur le climat et la nature",
                Qualifier: " de la ministre déléguée à l'égard de ces entités", Comma: true),
            Unseeded
        ];
        var articles = decrees.Select(decree => Article(decree, spacedOrdinal: decree == Unseeded)).ToArray();
        using var provider = new Provider(decrees, articles);
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var register = await connector.ReadAsync(CancellationToken.None);
        var stock = await connector.ReadHistoricalAsync(CancellationToken.None);
        var measures = stock.Measures.ToDictionary(measure => measure.ActNumber);

        Assert.Equal(1, provider.ArchiveDownloads);
        Assert.Equal(Archive, stock.ArchiveName);
        Assert.Equal(register.ProviderUpdatedAt, stock.ProviderUpdatedAt);
        Assert.Equal(register.Document.Sha256, stock.RegisterSha256);
        Assert.Equal(decrees.Length, stock.RegisteredEligible);
        Assert.Equal((0, 0, 0), (stock.Ambiguous, stock.Missing, stock.Unsupported));
        Assert.Equal(decrees.Select(decree => decree.Number).Order(), measures.Keys.Order());
        foreach (var (decree, article) in decrees.Zip(articles))
        {
            var measure = measures[decree.Number];
            Assert.Equal($"recusals:decret:{decree.Number}", measure.Id);
            Assert.Equal(register.Decrees.Single(row => row.ActNumber == decree.Number).Id, measure.Id);
            Assert.Equal(decree.Role, measure.Role);
            Assert.Equal(decree.Scope, measure.Scope);
            Assert.Equal(decree.Recipient[3..], measure.TransferTo);
            Assert.Equal(decree.Basis, measure.LegalBasis);
            Assert.Equal(decree.Signed, measure.SignedAt);
            Assert.Equal(decree.Published, measure.Document.PublishedAt);
            Assert.Equal(decree.Effective, measure.EffectiveAt);
            Assert.Equal($"{Legifrance}/jorf/id/{decree.Cid}", measure.ReferenceUrl);
            Assert.Equal(decree.Reference, measure.RegisteredReferenceUrl);
            Assert.Equal($"{Legifrance}/jorf/article_jo/{decree.ArticleId}", measure.Document.Url);
            Assert.Contains(article.Path, measure.Locator);
            Assert.Equal(Archive, measure.Document.Filename);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(article.Content)), measure.Document.Sha256);
        }
    }

    [Theory]
    [InlineData("wrong number", 0, 1, 0)]
    [InlineData("wrong date", 0, 1, 0)]
    [InlineData("wrong cid", 0, 1, 0)]
    [InlineData("wrong NOR", 0, 1, 0)]
    [InlineData("ambiguous transfer", 0, 0, 1)]
    [InlineData("alternative transfer", 0, 0, 1)]
    [InlineData("joint transfer", 0, 0, 1)]
    [InlineData("different office transferring powers", 0, 0, 1)]
    [InlineData("multiple originals", 1, 0, 0)]
    public async Task UnsupportedOrConflictingEvidenceProducesNoArchiveMeasure(string problem, int ambiguous, int missing,
        int unsupported)
    {
        var registered = Unseeded;
        var candidate = Unseeded;
        switch (problem)
        {
            case "wrong number": candidate = candidate with { Number = "2025-1161" }; break;
            case "wrong date": candidate = candidate with { Signed = "2025-12-04" }; break;
            case "wrong cid": candidate = candidate with { Cid = "JORFTEXT000052993295" }; break;
            case "wrong NOR":
                registered = registered with { CidLink = false };
                candidate = candidate with { Nor = "PRMX2533536D" };
                break;
            case "ambiguous transfer": candidate = candidate with { Recipient = "le Premier ministre et la ministre du travail" }; break;
            case "alternative transfer": candidate = candidate with { Recipient = "le Premier ministre ou par le ministre du travail" }; break;
            case "joint transfer": candidate = candidate with { Recipient = "le Premier ministre et par le ministre du travail" }; break;
            case "different office transferring powers": candidate = candidate with { Qualifier = " de la ministre du travail" }; break;
        }

        var articles = problem == "multiple originals"
            ? new[] { Article(candidate), Article(candidate with { ArticleId = "JORFARTI000052993295" }, singleQuotes: true) }
            : new[] { Article(candidate) };
        using var provider = new Provider([registered], articles);
        var connector = new RecusalConnector(provider, TimeProvider.System);

        var stock = await connector.ReadHistoricalAsync(CancellationToken.None);

        Assert.Empty(stock.Measures);
        Assert.Equal(Archive, stock.ArchiveName);
        Assert.Equal(1, stock.RegisteredEligible);
        Assert.Equal((ambiguous, missing, unsupported), (stock.Ambiguous, stock.Missing, stock.Unsupported));
    }

    [Fact]
    public async Task PartialStockReportsCompletenessAndKeepsThePublishedRegisterReference()
    {
        var supported = Unseeded with { ReferenceOverride = $"{Legifrance}/loda/id/{Unseeded.Cid}/?isSuggest=true" };
        var missing = Unseeded with { Number = "2025-1161", Cid = "JORFTEXT000052993291" };
        var unsupported = Unseeded with { Number = "2025-1162", Cid = "JORFTEXT000052993292", ArticleId = "JORFARTI000052993292",
            Scope = "reste chargé des affaires de la compétence de son ministère." };
        using var provider = new Provider([supported, missing, unsupported], [Article(supported, singleQuotes: true), Article(unsupported)]);
        var connector = new RecusalConnector(provider, TimeProvider.System);
        var stock = await connector.ReadHistoricalAsync(CancellationToken.None);

        var measure = Assert.Single(stock.Measures);
        Assert.Equal(supported.Reference, measure.RegisteredReferenceUrl);
        Assert.Equal($"{Legifrance}/jorf/id/{supported.Cid}", measure.ReferenceUrl);
        Assert.Equal(Archive, stock.ArchiveName);
        Assert.Equal(new DateTime(2026, 11, 8, 14, 0, 0), stock.EditionOrder);
        Assert.Equal(new DateTimeOffset(2026, 5, 20, 8, 0, 0, TimeSpan.Zero), stock.ProviderUpdatedAt);
        Assert.Matches("^[0-9a-f]{64}$", stock.RegisterSha256);
        Assert.Equal(3, stock.RegisteredEligible);
        Assert.Equal((0, 1, 1), (stock.Ambiguous, stock.Missing, stock.Unsupported));
    }

    [Fact]
    public async Task EmptyRegisterReturnsTheStockEditionWithoutDownloadingItsBody()
    {
        using var provider = new Provider([], []);
        var connector = new RecusalConnector(provider, TimeProvider.System);

        var stock = await connector.ReadHistoricalAsync(CancellationToken.None);

        Assert.Empty(stock.Measures);
        Assert.Equal(Archive, stock.ArchiveName);
        Assert.Equal((0, 0, 0, 0), (stock.RegisteredEligible, stock.Ambiguous, stock.Missing, stock.Unsupported));
        Assert.Equal(0, provider.ArchiveDownloads);
    }

    private static (string Path, byte[] Content) Article(Decree decree, bool spacedOrdinal = false, bool singleQuotes = false)
    {
        var path = $"article/JORF/ARTI/00/00/00/00/00/{decree.ArticleId}.xml";
        var content = new XElement("CONTENU", new XElement("p"));
        var paragraph = content.Element("p")!;
        var scope = decree.Scope.Split(" - ", StringSplitOptions.None);
        paragraph.Add($"{decree.Role}{(decree.Comma ? "," : "")} {scope[0]}");
        foreach (var item in scope.Skip(1))
        {
            paragraph.Add(new XElement("br"), $"- {item}");
        }
        paragraph.Add(new XElement("br"), "Conformément à l’", new XElement("a", $"article {decree.Basis}"),
            $" du décret du 22 janvier 1959 susvisé, les attributions correspondantes{decree.Qualifier} sont exercées par {decree.Recipient}.");
        var xml = new XElement("ARTICLE",
            new XElement("META",
                new XElement("META_COMMUN", new XElement("ID", decree.ArticleId), new XElement("ORIGINE", "JORF"), new XElement("URL", path)),
                new XElement("META_SPEC", new XElement("META_ARTICLE", new XElement("NUM", spacedOrdinal ? " 1 " : "1")))),
            new XElement("CONTEXTE", new XElement("TEXTE", new XAttribute("cid", decree.Cid), new XAttribute("nature", "DECRET"),
                new XAttribute("num", decree.Number), new XAttribute("nor", decree.Nor), new XAttribute("date_publi", decree.Published),
                new XAttribute("date_signature", decree.Signed),
                new XElement("TITRE_TXT", new XAttribute("id_txt", decree.Cid), decree.Title))),
            new XElement("VERSIONS", new[] { decree.Effective, decree.LaterVersion }.OfType<string>()
                .Select(date => new XElement("VERSION", new XElement("LIEN_ART", new XAttribute("origine", "LEGI"),
                    new XAttribute("num", "1"), new XAttribute("debut", date))))),
            new XElement("BLOC_TEXTUEL", content));
        var serialized = xml.ToString(SaveOptions.DisableFormatting);
        if (singleQuotes)
        {
            serialized = serialized.Replace($"nature=\"DECRET\" num=\"{decree.Number}\"",
                $"nature = 'DECRET' num = '{decree.Number}'", StringComparison.Ordinal);
        }

        return ($"jorf/global/{path}", Encoding.UTF8.GetBytes(serialized));
    }

    private sealed record Decree(string Number, string Signed, string Published, string Nor, string Cid, string ArticleId,
        string Role, string Scope, string Basis = "2-1", string Recipient = "le Premier ministre", string Qualifier = "",
        bool Comma = false, bool CidLink = false, string? LaterVersion = null, string? ReferenceOverride = null)
    {
        private DateOnly Signature => DateOnly.ParseExact(Signed, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        public string Title => $"Décret n° {Number} du {Signature.ToString("d MMMM yyyy", French)} pris en application de l'article {Basis} du décret n° 59-178 du 22 janvier 1959 relatif aux attributions des ministres";
        public string Effective => DateOnly.ParseExact(Published, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(1)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        public string Reference => ReferenceOverride ?? (CidLink ? $"{Legifrance}/jorf/id/{Cid}" :
            $"{Legifrance}/eli/decret/{Signature.ToString("yyyy/M/d", CultureInfo.InvariantCulture)}/{Nor}/jo/texte");
    }

    private sealed class Provider(Decree[] decrees, (string Path, byte[] Content)[] articles) : HttpMessageHandler, IHttpClientFactory
    {
        public int ArchiveDownloads { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.RequestUri!.AbsoluteUri switch
            {
                "https://www.data.gouv.fr/api/1/datasets/5a3a630088ee38031ddf0a1e/" => new StringContent(JsonSerializer.Serialize(new
                {
                    resources = new[] { new { format = "xml", type = "main", url = Export, last_modified = "2026-05-20T08:00:00Z" } }
                }), Encoding.UTF8, "application/json"),
                Export => new StringContent(new XElement("Gouvernements", new XElement("Gouvernement", new XElement("Ministere",
                    decrees.Select(decree => new XElement("Ministre", new XElement("Fonction", "Fonction déclarée au registre"),
                        new XElement("Decret_conflit_2_1", new XElement("Titre_decret", decree.Title),
                            new XElement("Url_decret", decree.Reference))))))).ToString(), Encoding.UTF8, "application/xml"),
                JorfConnector.ExportBaseUrl => new StringContent($"<a href=\"{Archive}\">Stock JORF</a>"),
                JorfConnector.ExportBaseUrl + Archive => new ByteArrayContent(Stock()),
                _ => throw new InvalidOperationException($"Appel inattendu à {request.RequestUri}.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }

        private byte[] Stock()
        {
            ArchiveDownloads++;
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            {
                foreach (var (path, content) in articles)
                {
                    using var data = new MemoryStream(content);
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = data });
                }
            }
            return output.ToArray();
        }
    }
}
