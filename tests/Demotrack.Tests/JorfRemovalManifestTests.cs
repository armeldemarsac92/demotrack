using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Demotrack.Canonical;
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

    [Theory]
    [InlineData("stock:articles:")]
    [InlineData("stock:articles:JORFARTI000000000001,")]
    [InlineData("stock:articles:JORFARTI000000000001, JORFARTI000000000002")]
    [InlineData("stock:articles:JORFTEXT000000000001")]
    [InlineData("stock:articles:jorfarti000000000001")]
    public void ManualStockArticleSelectorRequiresExactOfficialArticleIds(string selector) =>
        Assert.False(CanonicalImports.IsSupported(JorfConnector.Source, selector));

    [Fact]
    public void ManualStockArticleSelectorCanonicalizesOrderAndDuplicates()
    {
        const string otherArticleId = "JORFARTI000000000003";
        const string selector = $"stock:articles:{otherArticleId},{ArticleId},{otherArticleId}";
        Assert.True(CanonicalImports.IsSupported(JorfConnector.Source, selector));
        Assert.Equal([ArticleId, otherArticleId], Assert.IsType<string[]>(JorfConnector.ReadStockArticleSelection(selector)));
    }

    [Fact]
    public void ReadsASecondmentProofFromItsCapturedArticle()
    {
        const string excerpt = "Mme Léa ROBIN est maintenue en détachement à compter du 1er septembre 2026.";
        var article = new JorfMeasureArticle(TextId, ArticleId, ArticlePath + ".xml", "Décret portant maintien en détachement",
            JorfConnector.ContinuedSecondment, [excerpt]);
        var fact = Assert.Single(JorfConnector.ReadMeasureResponse(article, """
            {"facts":[
              {"article":"JORFARTI000000000002","kind":"maintien_detachement","name":"Léa ROBIN",
               "effective_at":"2026-09-01","segment":1,"scope_segment":null,"conditional":false,"scope_end_segment":null},
              {"article":"JORFARTI000000000002","kind":"delegation_signature","name":"Léa ROBIN",
               "effective_at":null,"segment":1,"scope_segment":1,"conditional":false,"scope_end_segment":4}]}
            """));

        Assert.Equal(ArticleId, fact.ArticleId);
        Assert.Equal(excerpt, fact.Excerpt);
        Assert.Equal("2026-09-01", fact.EffectiveAt);
        Assert.Null(fact.ExtractedRoleTitle);
    }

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
        const string secondmentTitle = "Arrêté portant maintien en détachement";
        const string secondment = "Mme Camille EXEMPLE est maintenue en position de détachement.";
        const string secondmentTextId = "JORFTEXT000000000004";
        const string secondmentArticleId = "JORFARTI000000000005";
        const string nominationTitle = "Arrêté portant nomination dans les services déconcentrés";
        const string nomination = "Mme Léa ROBIN est nommée directrice des services déconcentrés.";
        const string nominationTextId = "JORFTEXT000000000006";
        const string nominationArticleId = "JORFARTI000000000007";
        const string mismatchedArticleId = "JORFARTI000000000008";
        var prefix = stock ? "jorf/global/" : Edition + "/jorf/global/";
        var structurePath = $"texte/struct/JORF/TEXT/{TextId}.xml";
        var versionPath = $"texte/version/JORF/TEXT/{TextId}.xml";
        var articlePath = ArticlePath + ".xml";
        var otherArticlePath = $"article/JORF/ARTI/{otherArticleId}.xml";
        var secondmentStructurePath = $"texte/struct/JORF/TEXT/{secondmentTextId}.xml";
        var secondmentVersionPath = $"texte/version/JORF/TEXT/{secondmentTextId}.xml";
        var secondmentArticlePath = $"article/JORF/ARTI/{secondmentArticleId}.xml";
        var nominationStructurePath = $"texte/struct/JORF/TEXT/{nominationTextId}.xml";
        var nominationVersionPath = $"texte/version/JORF/TEXT/{nominationTextId}.xml";
        var nominationArticlePath = $"article/JORF/ARTI/{nominationArticleId}.xml";
        var mismatchedArticlePath = $"article/JORF/ARTI/{mismatchedArticleId}.xml";
        var archive = Gzip(Tar(
            Xml(structurePath, $"""
                <TEXTELR>{Meta(TextId, structurePath, $"<META_SPEC>{Chronicle(TextId)}</META_SPEC>")}<STRUCT>
                  <LIEN_ART id="{ArticleId}"/><LIEN_ART id="{otherArticleId}"/>
                </STRUCT></TEXTELR>
                """),
            Xml(versionPath, Version(TextId, versionPath, title)),
            Xml(articlePath, Article(TextId, ArticleId, articlePath, title, $"<p>{individual}</p><p>{alternate}</p>")),
            Xml(otherArticlePath, Article(TextId, otherArticleId, otherArticlePath, secondmentTitle, $"<p>{secondment}</p>")),
            Xml(secondmentStructurePath, $"""
                <TEXTELR>{Meta(secondmentTextId, secondmentStructurePath, $"<META_SPEC>{Chronicle(secondmentTextId)}</META_SPEC>")}
                  <STRUCT><LIEN_ART id="{secondmentArticleId}"/></STRUCT>
                </TEXTELR>
                """),
            Xml(secondmentVersionPath, Version(secondmentTextId, secondmentVersionPath, secondmentTitle)),
            Xml(secondmentArticlePath, Article(secondmentTextId, secondmentArticleId, secondmentArticlePath, secondmentTitle,
                $"<p>{secondment}</p>")),
            Xml(nominationStructurePath, $"""
                <TEXTELR>{Meta(nominationTextId, nominationStructurePath, $"<META_SPEC>{Chronicle(nominationTextId)}</META_SPEC>")}
                  <STRUCT><LIEN_ART id="{nominationArticleId}"/><LIEN_ART id="{mismatchedArticleId}"/></STRUCT>
                </TEXTELR>
                """),
            Xml(nominationVersionPath, Version(nominationTextId, nominationVersionPath, nominationTitle)),
            Xml(nominationArticlePath, Article(nominationTextId, nominationArticleId, nominationArticlePath, nominationTitle,
                $"<p>{nomination}</p>")),
            Xml(mismatchedArticlePath, Article(nominationTextId, mismatchedArticleId, mismatchedArticlePath,
                "Arrêté portant nomination dans les services centraux", $"<p>{nomination}</p>"))));

        var connector = new JorfConnector(new ArchiveClientFactory(archive), TimeProvider.System);
        var edition = new JorfStockEdition($"Freemium_jorf_global_{Edition}.tar.gz", new DateTime(2026, 12, 10));
        var captured = await (stock
            ? connector.ReadFullStockAsync(CancellationToken.None, edition)
            : connector.ReadAsync($"JORF_{Edition}.tar.gz", CancellationToken.None));

        Assert.Equal(JorfConnector.AnalysisExtractionVersion, captured.AnalysisVersion);
        var measures = Assert.IsAssignableFrom<IReadOnlyList<JorfMeasureArticle>>(captured.MeasureArticles);
        Assert.Equal(4, measures.Count);
        var delegation = Assert.Single(measures, article => article.Kind == JorfConnector.SignatureDelegation);
        Assert.Equal((TextId, ArticleId, prefix + articlePath, title),
            (delegation.TextId, delegation.ArticleId, delegation.Path, delegation.Title));
        Assert.Equal([individual, alternate], delegation.Segments);
        var continuation = Assert.Single(measures, article => article.Kind == JorfConnector.ContinuedSecondment);
        Assert.Equal((secondmentTextId, secondmentArticleId, prefix + secondmentArticlePath, secondmentTitle),
            (continuation.TextId, continuation.ArticleId, continuation.Path, continuation.Title));
        Assert.Equal([secondment], continuation.Segments);
        var institutional = Assert.Single(measures, article => article.ArticleId == nominationArticleId);
        Assert.Equal((nominationTextId, nominationArticleId, prefix + nominationArticlePath, nominationTitle),
            (institutional.TextId, institutional.ArticleId, institutional.Path, institutional.Title));
        Assert.Equal([nomination], institutional.Segments);
        var articleWithDifferentTitle = Assert.Single(measures, article => article.ArticleId == mismatchedArticleId);
        Assert.Equal((JorfConnector.InstitutionalMeasureKind, nominationTitle),
            (articleWithDifferentTitle.Kind, articleWithDifferentTitle.Title));
        Assert.Equal(3, captured.Acts.Count);
        Assert.All(captured.Acts, act => Assert.Empty(act.Facts));

        if (stock)
        {
            var oldFact = new JorfFact("sibling", "nomination", "Léa PETIT", null, mismatchedArticleId, "loc", nomination);
            var withDirectFact = captured with
            {
                Acts = captured.Acts.Select(act => act.JorfText == nominationTextId ? act with { Facts = [oldFact] } : act)
                    .ToArray()
            };
            var baseId = Guid.NewGuid();
            var selected = JorfArchiveMeasures.SelectStockArticles(withDirectFact, baseId, [nominationArticleId]);
            Assert.Same(institutional, Assert.Single(selected.MeasureArticles!));
            Assert.Empty(Assert.Single(selected.Acts).Facts);
            Assert.Equal(captured.Stock, selected.Stock);
            Assert.Equal(JorfObservations.DocumentVersion(captured), JorfObservations.DocumentVersion(selected));
            var patch = JorfObservations.BuildSnapshot(selected, CancellationToken.None);
            Assert.Equal(baseId, patch.JorfStockArticleBaseId);
            Assert.Equal(captured.Document.ExternalId, patch.Document.ExternalId);
            Assert.Equal(captured.Document.Sha256, patch.Document.Sha256);
            Assert.StartsWith($"rules:34:stock:1990-2026:articles:{baseId:D}:", patch.Document.Version);
            Assert.Equal(new NominalArticleScope(nominationTextId, nominationArticleId, new DateOnly(2026, 12, 10)),
                Assert.Single(patch.ReplacedArticles!));
            Assert.Empty(patch.MinimumCoverage);
            Assert.Null(patch.CoverageStart);
            Assert.Null(patch.CoverageEnd);
            Assert.Null(patch.ReplacedNominalTexts);
            Assert.Null(patch.RemovedNominalObjects);
            Assert.Throws<InvalidDataException>(() =>
                JorfArchiveMeasures.SelectStockArticles(captured, baseId, ["JORFARTI999999999999"]));
        }

        (string, byte[]) Xml(string path, string xml) => (prefix + path, Encoding.UTF8.GetBytes(xml));
        static string Chronicle(string textId) => $"""
            <META_TEXTE_CHRONICLE><CID>{textId}</CID><DATE_PUBLI>2026-12-10</DATE_PUBLI></META_TEXTE_CHRONICLE>
            """;
        static string Version(string textId, string path, string title) => $"""
            <TEXTE_VERSION>{Meta(textId, path, $"""
                <META_SPEC>{Chronicle(textId)}<META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL></META_TEXTE_VERSION></META_SPEC>
                """)}</TEXTE_VERSION>
            """;
        static string Meta(string id, string path, string spec = "") => $"""
            <META><META_COMMUN><ID>{id}</ID><ORIGINE>JORF</ORIGINE><URL>{path}</URL><NATURE>ARRETE</NATURE>
            </META_COMMUN>{spec}</META>
            """;
        static string Article(string textId, string id, string path, string articleTitle, string content) => $"""
            <ARTICLE>{Meta(id, path)}
              <CONTEXTE><TEXTE cid="{textId}" nature="ARRETE" date_publi="2026-12-10">
                <TITRE_TXT id_txt="{textId}">{articleTitle}</TITRE_TXT>
              </TEXTE></CONTEXTE>
              <BLOC_TEXTUEL><CONTENU>{content}</CONTENU></BLOC_TEXTUEL>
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
