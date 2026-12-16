using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class JorfRemovalManifestTests
{
    private const string Edition = "20261210-114907";
    private const string Manifest = Edition + "/liste_suppression_jorf.dat";
    private const string TextId = "JORFTEXT000000000002";
    private const string ArticleId = "JORFARTI000000000001";
    private const string OmittedArticleId = "JORFARTI000000000004";
    private const string ArticlePath = "article/JORF/ARTI/00/00/00/00/00/" + ArticleId;
    private const string VersionPath = "texte/version/JORF/TEXT/00/00/00/00/00/" + TextId;
    private const string StructurePath = "texte/struct/JORF/TEXT/00/00/00/00/00/" + TextId;
    private const string ArticleRemoval = "jorf/global/" + ArticlePath;
    private const string ContainerRemoval = "jorf/global/conteneur/JORF/CONT/00/00/00/00/00/JORFCONT000000000003";
    private const string Publication = "2026-12-10";
    private const string Signature = "2026-12-09";
    private static readonly DateOnly PublishedOn = new(2026, 12, 10);

    [Fact]
    public async Task RemovalOnlyEditionPreservesEachObjectKindAndDeduplicatesRepeatedPaths()
    {
        var archive = Archive(Entry(Manifest, $"""
            jorf/global/{VersionPath}
            jorf/global/{StructurePath}
            {ArticleRemoval}
            {ArticleRemoval}
            {ContainerRemoval}
            """));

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
        var snapshot = await ReadArchive(Archive(
            Entry(Manifest, ArticleRemoval + "\r\n"),
            Article("DECRET", "Décret relatif aux archives", "<p>Disposition générale.</p>")));

        Assert.Equal(1, snapshot.Articles);
        Assert.Equal(new JorfRemovedNominalObject(JorfNominalObjectKind.Article, ArticleId),
            Assert.Single(snapshot.RemovedNominalObjects!));
    }

    [Theory]
    [InlineData(Signature)]
    [InlineData("2026-12-08")]
    public async Task NonNominalArticleScopeRequiresMatchingPublisherMetadata(string articleSignature)
    {
        const string title = "Loi relative aux archives";
        var snapshot = await ReadArchive(Archive(
            Structure(), Version("LOI", title),
            Article("LOI", title, "<p>Disposition générale.</p>", articleSignature)));

        Assert.Empty(snapshot.Acts);
        var version = Assert.Single(snapshot.ReplacedTexts!);
        Assert.Equal((TextId, PublishedOn), (version.TextId, version.PublishedOn));
        if (articleSignature == Signature)
        {
            var scope = Assert.Single(snapshot.ReplacedArticles!);
            Assert.Equal((TextId, ArticleId, PublishedOn, title), (scope.TextId, scope.ArticleId, scope.PublishedOn, scope.Title));
            Assert.Equal("Disposition générale.", Assert.Single(scope.Segments!));
        }
        else
        {
            Assert.Empty(snapshot.ReplacedArticles!);
        }
        Assert.Null(snapshot.RemovedNominalObjects);
    }

    [Fact]
    public async Task VersionAloneAttestsOnlyTheTextScope()
    {
        var snapshot = await ReadArchive(Archive(Version("DECRET", "Décret portant nomination")));

        var version = Assert.Single(snapshot.ReplacedTexts!);
        Assert.Equal((TextId, PublishedOn), (version.TextId, version.PublishedOn));
        Assert.Empty(snapshot.ReplacedArticles!);
        Assert.Null(snapshot.RemovedNominalObjects);
    }

    [Fact]
    public async Task DailyEditionKeepsSignedCabinetEvidence()
    {
        var snapshot = await ReadArchive(Cabinet());
        var fact = Assert.Single(Assert.Single(snapshot.Acts).Facts);
        Assert.Equal("Conseillère aux archives", fact.Cabinet!.Read()?.Role);
        var article = Assert.Single(snapshot.ReplacedArticles!);
        Assert.Equal(fact.ArticleId, article.ArticleId);
        Assert.Equal(new[] { fact.ContextExcerpt, fact.Excerpt }, article.Segments);
    }

    [PostgreSqlFact]
    public Task ChangedSignatureRetiresTheMandateAndKeepsTheAppointmentClause() =>
        WithDatabase(async (dataSource, db) =>
        {
            var projection = new IdentityProjection(dataSource);
            var first = await ReadArchive(Cabinet());
            const string stock = "Freemium_jorf_global_20261210-080000.tar.gz";
            var initial = first with
            {
                Document = first.Document with { ExternalId = stock, Url = JorfConnector.ExportBaseUrl + stock },
                Stock = new("stock", new DateOnly(1990, 1, 1), PublishedOn)
            };
            var accepted = await JorfStock.AcceptAsync(dataSource, initial, default);
            await projection.ProjectAsync(ObservationBatchAccepted.Create(accepted.BatchId!.Value, "jorf", accepted.Revision), default);
            Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));

            var correction = await ReadArchive(Archive(CabinetVersion("Autre FICTIF")));
            var changed = await JorfStock.AcceptAsync(dataSource, correction, default);
            Assert.Equal("accepted", changed.Outcome);
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
            Assert.Equal(ArticleId, await db.QuerySingleAsync<string>(
                "SELECT article_id FROM read_model.jorf_decision WHERE cabinet_issuer IS NULL"));
            Assert.True(await projection.RebuildAsync("jorf", default));
            Assert.Equal(0, await db.ExecuteScalarAsync<int>("SELECT count(*) FROM read_model.position"));
        });

    private const string CabinetTitle = "Arrêté du 9 décembre 2026 relatif à la composition du cabinet du Premier ministre";

    private static (string Path, byte[] Bytes) CabinetVersion(string signer) => Version("ARRETE", CabinetTitle, $"""
        <VISAS><CONTENU><p>Le Premier ministre,</p><p>Arrête :</p></CONTENU></VISAS>
        <SIGNATAIRES><CONTENU><p>Fait le 9 décembre 2026.</p><p>{signer}</p></CONTENU></SIGNATAIRES>
        """);

    internal static byte[] StructureArchive(string edition = Edition)
    {
        var (path, bytes) = Structure();
        return Archive((edition + path[Edition.Length..], bytes));
    }

    private static byte[] Cabinet() => Archive(
        Structure(), CabinetVersion("Nestor IMAGINAIRE"),
        Article("ARRETE", CabinetTitle, """
            <p>Sont nommés  au cabinet du Premier ministre :</p>
            <p>Conseillère aux archives : Mme Ariane&#160;FICTIVE, à compter du 10 décembre 2026.</p>
            """));

    [Theory]
    [InlineData("")]
    [InlineData(ContainerRemoval)]
    [InlineData(ArticleRemoval + "\njorf/global/unknown/" + ArticleId)]
    [InlineData("jorf/global/article/JORF/ARTI/00/00/00/00/01/" + ArticleId)]
    public async Task InvalidOrNonNominalManifestCannotQualifyAnEdition(string manifest)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(Archive(Entry(Manifest, manifest))));
    }

    [Fact]
    public async Task ManifestMustBeAtTheEditionRootAndUseUtf8()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadArchive(Archive(Entry("nested/" + Manifest, ArticleRemoval))));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadArchive(Archive((Manifest, [0xff]))));
    }

    [Fact]
    public async Task TruncatedTarOrGzipCannotPublishRemovals()
    {
        var tar = Tar(Entry(Manifest, ArticleRemoval));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(Gzip(tar[..^512])));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadArchive(Gzip(tar)[..^1]));
    }

    [Fact]
    public async Task ManifestDoesNotQualifyAnEditionWithNonconformingJorfXml()
    {
        var invalidArticle = Xml(ArticlePath, $"""
            <ARTICLE><META><META_COMMUN><ID>{OmittedArticleId}</ID><ORIGINE>JORF</ORIGINE>
              <URL>{ArticlePath}.xml</URL></META_COMMUN></META></ARTICLE>
            """);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadArchive(Archive(Entry(Manifest, ArticleRemoval), invalidArticle)));
    }

    private static (string Path, byte[] Bytes) Structure() => Xml(StructurePath, $"""
        <TEXTELR>{Meta(TextId, StructurePath)}
          <STRUCT><LIEN_ART id="{ArticleId}"/><LIEN_ART id="{OmittedArticleId}"/></STRUCT>
        </TEXTELR>
        """);

    private static (string Path, byte[] Bytes) Version(string nature, string title, string evidence = "") =>
        Xml(VersionPath, $"""
            <TEXTE_VERSION>{Meta(TextId, VersionPath, nature, $"""
                <META_SPEC>
                  <META_TEXTE_CHRONICLE><CID>{TextId}</CID><DATE_PUBLI>{Publication}</DATE_PUBLI>
                    <DATE_TEXTE>{Signature}</DATE_TEXTE></META_TEXTE_CHRONICLE>
                  <META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL></META_TEXTE_VERSION>
                </META_SPEC>
                """)}
              {evidence}
            </TEXTE_VERSION>
            """);

    private static (string Path, byte[] Bytes) Article(string nature, string title, string content, string signature = Signature) =>
        Xml(ArticlePath, $"""
            <ARTICLE>{Meta(ArticleId, ArticlePath, nature)}
              <CONTEXTE><TEXTE cid="{TextId}" nature="{nature}" date_publi="{Publication}" date_signature="{signature}">
                <TITRE_TXT id_txt="{TextId}">{title}</TITRE_TXT>
              </TEXTE></CONTEXTE>
              <BLOC_TEXTUEL><CONTENU>{content}</CONTENU></BLOC_TEXTUEL>
            </ARTICLE>
            """);

    private static string Meta(string id, string path, string nature = "DECRET", string details = "") => $"""
        <META><META_COMMUN><ID>{id}</ID><ORIGINE>JORF</ORIGINE><URL>{path}.xml</URL><NATURE>{nature}</NATURE>
        </META_COMMUN>{details}</META>
        """;

    private static (string Path, byte[] Bytes) Xml(string path, string xml) =>
        Entry($"{Edition}/jorf/global/{path}.xml", xml);

    private static (string Path, byte[] Bytes) Entry(string path, string value) =>
        (path, Encoding.UTF8.GetBytes(value));

    private static Task<JorfSnapshot> ReadArchive(byte[] archive) =>
        new JorfConnector(new ArchiveClientFactory(archive), TimeProvider.System)
            .ReadAsync($"JORF_{Edition}.tar.gz", CancellationToken.None);

    private static byte[] Archive(params (string Path, byte[] Bytes)[] entries) => Gzip(Tar(entries));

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
