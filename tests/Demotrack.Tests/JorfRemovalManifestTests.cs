using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class JorfRemovalManifestTests
{
    private const string Edition = "20261210-114907";
    private const string Manifest = Edition + "/liste_suppression_jorf.dat";
    private const string TextId = "JORFTEXT000000000002";
    private const string ArticleId = "JORFARTI000000000001";
    private const string ArticlePath = "article/JORF/ARTI/00/00/00/00/00/" + ArticleId;
    private const string ArticleRemoval = "jorf/global/" + ArticlePath;
    private const string ContainerRemoval = "jorf/global/conteneur/JORF/CONT/00/00/00/00/00/JORFCONT000000000003";

    private static readonly string ArticleXml = $"""
            <ARTICLE>
              <META><META_COMMUN><ID>{ArticleId}</ID><ORIGINE>JORF</ORIGINE><URL>{ArticlePath}.xml</URL></META_COMMUN></META>
              <CONTEXTE><TEXTE cid="{TextId}" nature="DECRET" date_publi="2026-12-10"/></CONTEXTE>
              <BLOC_TEXTUEL><CONTENU><p>Disposition générale.</p></CONTENU></BLOC_TEXTUEL>
            </ARTICLE>
            """;

    [Fact]
    public async Task RemovalOnlyEditionPreservesEachObjectKindAndDeduplicatesRepeatedPaths()
    {
        var archive = Gzip(Tar((Manifest, Encoding.UTF8.GetBytes($"""
            jorf/global/texte/version/JORF/TEXT/00/00/00/00/00/{TextId}
            jorf/global/texte/struct/JORF/TEXT/00/00/00/00/00/{TextId}
            {ArticleRemoval}
            {ArticleRemoval}
            {ContainerRemoval}
            """))));

        var snapshot = await ReadArchive(archive);
        Assert.Empty(snapshot.Acts);
        Assert.Equal(0, snapshot.Texts);
        Assert.Equal(0, snapshot.Articles);
        Assert.Equal(
            [
                new JorfRemovedNominalObject(JorfNominalObjectKind.TextStructure, TextId),
                new JorfRemovedNominalObject(JorfNominalObjectKind.TextVersion, TextId),
                new JorfRemovedNominalObject(JorfNominalObjectKind.Article, ArticleId)
            ],
            snapshot.RemovedNominalObjects!.OrderBy(removal => removal.Kind));
    }

    [Fact]
    public async Task RemovalAndPositiveXmlForTheSameObjectReachTheSnapshot()
    {
        var archive = Gzip(Tar(
            (Manifest, Encoding.UTF8.GetBytes(ArticleRemoval + "\r\n")),
            (Edition + "/" + ArticleRemoval + ".xml", Encoding.UTF8.GetBytes(ArticleXml))));

        var snapshot = await ReadArchive(archive);
        Assert.Equal(1, snapshot.Articles);
        Assert.Equal(new JorfRemovedNominalObject(JorfNominalObjectKind.Article, ArticleId),
            Assert.Single(snapshot.RemovedNominalObjects!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureRetainsOnlyMatchedMeasureArticlesWithAllSegments(bool stock)
    {
        const string title = "Arrêté portant délégation de signature";
        const string individual = "Délégation est donnée à Mme Ana MOREL, à l’effet de signer les décisions.";
        const string alternate = "Mme Léa PETIT reçoit délégation pour signer les actes de la direction.";
        const string otherArticleId = "JORFARTI000000000003";
        const string chronicle = $"""
            <META_TEXTE_CHRONICLE><CID>{TextId}</CID><DATE_PUBLI>2026-12-10</DATE_PUBLI></META_TEXTE_CHRONICLE>
            """;
        var prefix = stock ? "jorf/global/" : Edition + "/jorf/global/";
        var structurePath = $"texte/struct/JORF/TEXT/{TextId}.xml";
        var versionPath = $"texte/version/JORF/TEXT/{TextId}.xml";
        var articlePath = ArticlePath + ".xml";
        var otherArticlePath = $"article/JORF/ARTI/{otherArticleId}.xml";
        var archive = Gzip(Tar(
            Xml(structurePath, $"""
                <TEXTELR>{Meta(TextId, structurePath, $"<META_SPEC>{chronicle}</META_SPEC>")}<STRUCT>
                  <LIEN_ART id="{ArticleId}"/><LIEN_ART id="{otherArticleId}"/>
                </STRUCT></TEXTELR>
                """),
            Xml(versionPath, $"""
                <TEXTE_VERSION>{Meta(TextId, versionPath, $"""
                    <META_SPEC>{chronicle}<META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL></META_TEXTE_VERSION></META_SPEC>
                    """)}</TEXTE_VERSION>
                """),
            Xml(articlePath, Article(ArticleId, articlePath, title)),
            Xml(otherArticlePath, Article(otherArticleId, otherArticlePath, "Arrêté portant maintien en détachement"))));

        var connector = new JorfConnector(new ArchiveClientFactory(archive), TimeProvider.System);
        var edition = new JorfStockEdition($"Freemium_jorf_global_{Edition}.tar.gz", new DateTime(2026, 12, 10));
        var legacy = await Read();
        var captured = await Read(captureMeasureArticles: true);

        Assert.Null(legacy.MeasureArticles);
        Assert.Equal(individual, Assert.Single(Assert.Single(legacy.Acts).Facts).Excerpt);
        var measure = Assert.Single(captured.MeasureArticles!);
        Assert.Equal((TextId, ArticleId, prefix + articlePath, title, "delegation_signature"),
            (measure.TextId, measure.ArticleId, measure.Path, measure.Title, measure.Kind));
        Assert.Equal([individual, alternate], measure.Segments);
        Assert.Equal(TextId, Assert.Single(captured.Acts).JorfText);
        Assert.Empty(captured.Acts[0].Facts);
        Assert.Equal(legacy.ReplacedArticles, captured.ReplacedArticles);

        Task<JorfSnapshot> Read(bool captureMeasureArticles = false) => stock
            ? connector.ReadFullStockAsync(CancellationToken.None, edition, captureMeasureArticles)
            : connector.ReadAsync($"JORF_{Edition}.tar.gz", CancellationToken.None, captureMeasureArticles);

        (string, byte[]) Xml(string path, string xml) => (prefix + path, Encoding.UTF8.GetBytes(xml));
        static string Meta(string id, string path, string spec = "") => $"""
            <META><META_COMMUN><ID>{id}</ID><ORIGINE>JORF</ORIGINE><URL>{path}</URL><NATURE>ARRETE</NATURE>
            </META_COMMUN>{spec}</META>
            """;
        static string Article(string id, string path, string articleTitle) => $"""
            <ARTICLE>{Meta(id, path)}
              <CONTEXTE><TEXTE cid="{TextId}" nature="ARRETE" date_publi="2026-12-10">
                <TITRE_TXT id_txt="{TextId}">{articleTitle}</TITRE_TXT>
              </TEXTE></CONTEXTE>
              <BLOC_TEXTUEL><CONTENU><p>{individual}</p><p>{alternate}</p></CONTENU></BLOC_TEXTUEL>
            </ARTICLE>
            """;
    }

    [Theory]
    [InlineData("")]
    [InlineData(ContainerRemoval)]
    [InlineData(ArticleRemoval + "\njorf/global/unknown/" + ArticleId)]
    [InlineData("jorf/global/article/JORF/ARTI/00/00/00/00/01/" + ArticleId)]
    [InlineData("jorf/global/article/JORF/ARTI/00/00/00/../00/" + ArticleId)]
    public async Task InvalidOrNonNominalManifestCannotQualifyAnEdition(string manifest)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadArchive(Gzip(Tar((Manifest, Encoding.UTF8.GetBytes(manifest))))));
    }

    [Fact]
    public async Task ManifestMustBeAtTheEditionRootAndUseUtf8()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadArchive(Gzip(Tar(("nested/" + Manifest, Encoding.UTF8.GetBytes(ArticleRemoval))))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadArchive(Gzip(Tar((Manifest, [0xff])))));
    }

    [Fact]
    public async Task TruncatedTarOrGzipCannotPublishRemovals()
    {
        var tar = Tar((Manifest, Encoding.UTF8.GetBytes(ArticleRemoval)));

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(Gzip(tar[..^512])));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(Gzip(tar)[..^1]));
    }

    [Fact]
    public async Task TruncatedEditionCannotPublishAnArticleWithoutItsTrailingManifest()
    {
        var article = (Edition + "/" + ArticleRemoval + ".xml", Encoding.UTF8.GetBytes(ArticleXml));
        // A truncated tar can contain an intact article and omit every following entry.
        var prefix = Tar(article)[..^1024];
        var complete = Gzip(Tar(article, (Manifest, Encoding.UTF8.GetBytes(ArticleRemoval))));

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(Gzip(prefix)));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(complete[..^1]));
    }

    private static Task<JorfSnapshot> ReadArchive(byte[] archive) =>
        new JorfConnector(new ArchiveClientFactory(archive), TimeProvider.System)
            .ReadAsync($"JORF_{Edition}.tar.gz", CancellationToken.None);

    private static byte[] Tar(params (string Path, byte[] Bytes)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var tar = new TarWriter(buffer, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                using var data = new MemoryStream(bytes);
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, path) { DataStream = data });
            }
        }

        return buffer.ToArray();
    }

    private static byte[] Gzip(byte[] tar)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(tar);
        }

        return buffer.ToArray();
    }

    private sealed class ArchiveClientFactory(byte[] archive) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ArchiveHandler(archive));
    }

    private sealed class ArchiveHandler(byte[] archive) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { RequestMessage = request, Content = new ByteArrayContent(archive) });
    }
}
