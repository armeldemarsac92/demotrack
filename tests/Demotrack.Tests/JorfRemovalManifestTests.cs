using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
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
    private const string AttributionStock = "Freemium_jorf_global_20261210-114907.tar.gz";
    private const string AttributionHolder = "Ariane FICTIVE";
    private const string AttributionRole =
        "ministre déléguée auprès du ministre des cartes imaginaires, chargée des indices fictifs, " +
        "et auprès du ministre des ateliers imaginaires, chargée des plans factices";
    private const string CitedDecree = "JORFTEXT000000000005";
    private const string InitialDate = "2999-01-01";
    private const string GovernmentTitle = "Décret du 9 décembre 2026 relatif à la composition du Gouvernement";
    private const string GovernmentAppointment = "<p>Sont nommés ministres :</p><p>Mme Ariane FICTIVE, ministre des archives.</p>";
    private const string PublicationClause = "<p>Le présent décret entrera en vigueur le 11 décembre 2026.</p>";
    private static readonly DateOnly PublishedOn = new(2026, 12, 10);

    [Fact]
    public async Task CompleteStockAttestsTheSignedHolderAndBothResponsibilities()
    {
        var snapshot = await ReadAttributions(AttributionArchive());

        Assert.Equal(AttributionStock, snapshot.Document.ExternalId);
        var proof = Assert.Single(snapshot.AttributionProofs!);
        Assert.Equal((TextId, ArticleId, new DateOnly(2026, 12, 9), PublishedOn),
            (proof.TextId, proof.ArticleId, proof.SignedAt, proof.PublishedAt));
        Assert.Equal((AttributionHolder, AttributionRole), (proof.PersonName, proof.AuthorityRole));
        Assert.Equal(new[]
        {
            "ministre déléguée auprès du ministre des cartes imaginaires, chargée des indices fictifs",
            "ministre déléguée auprès du ministre des ateliers imaginaires, chargée des plans factices"
        }, proof.AppointmentRoles);
        Assert.Equal($"Mme {AttributionHolder}, {AttributionRole}, traite des dossiers de démonstration.", proof.ArticleExcerpt);
        Assert.Equal($"La {AttributionRole},\n{AttributionHolder}", proof.SignatureExcerpt);
        Assert.Equal($"jorf/global/{ArticlePath}.xml :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 1 ({ArticleId})", proof.ArticleLocator);
        Assert.Equal($"jorf/global/{VersionPath}.xml :: /TEXTE_VERSION/SIGNATAIRES/CONTENU/div[1] ({TextId})", proof.SignatureLocator);
        Assert.Equal($"jorf/global/{StructurePath}.xml :: /TEXTELR/STRUCT/LIEN_ART[1] ({TextId})", proof.StructureLocator);
        Assert.Equal(new JorfAttributionSourceCitation(CitedDecree, new DateOnly(2026, 12, 8),
            $"jorf/global/{VersionPath}.xml :: /TEXTE_VERSION/META/META_SPEC/META_TEXTE_VERSION/LIENS/LIEN[1] ({TextId})"),
            Assert.Single(proof.SourceCitations));
    }

    [Fact]
    public async Task CompleteStockRejectsAnUnattestedHolderWithoutFailingTheRead()
    {
        Assert.Empty((await ReadAttributions(AttributionArchive(signer: "Autre FICTIVE"))).AttributionProofs!);
        Assert.Empty((await ReadAttributions(AttributionArchive(citationDirection: "cible"))).AttributionProofs!);
        Assert.Empty((await ReadAttributions(AttributionArchive(structureStart: Publication))).AttributionProofs!);
        Assert.Empty((await ReadAttributions(AttributionArchive(role: "ministre des cartes imaginaires"))).AttributionProofs!);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GovernmentRegisterIncludesArticlesWithoutAppointments(bool stock)
    {
        var snapshot = await ReadGovernmentArchive(stock, GovernmentStructure(), Version("DECRET", GovernmentTitle),
            Article("DECRET", GovernmentTitle, GovernmentAppointment),
            Article("DECRET", GovernmentTitle, PublicationClause, id: OmittedArticleId));

        var act = Assert.Single(snapshot.Acts);
        Assert.Equal(ArticleId, Assert.Single(act.Facts).ArticleId);
        Assert.Equal(new[] { ArticleId, OmittedArticleId }, act.CompleteArticleIds);
        Assert.Null(act.Readings);
        var restored = JsonSerializer.Deserialize<JorfAct>(JsonSerializer.Serialize(act));
        Assert.Equal(act.CompleteArticleIds, restored!.CompleteArticleIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteGovernmentRegisterKeepsTheAppointment(bool stock)
    {
        var appointment = Article("DECRET", GovernmentTitle, GovernmentAppointment);
        var version = Version("DECRET", GovernmentTitle);
        var missing = await ReadGovernmentArchive(stock, GovernmentStructure(), version, appointment);
        var inconsistent = await ReadGovernmentArchive(stock, GovernmentStructure(), version, appointment,
            Article("DECRET", GovernmentTitle, PublicationClause, "2026-12-08", OmittedArticleId));
        var unknownContent = await ReadGovernmentArchive(stock, GovernmentStructure(), version, appointment,
            Article("DECRET", GovernmentTitle, "<unknown>Disposition générale.</unknown>", id: OmittedArticleId));
        var outsideContent = await ReadGovernmentArchive(stock, GovernmentStructure(), version, appointment,
            Article("DECRET", GovernmentTitle, PublicationClause, id: OmittedArticleId,
                outsideContent: "<unknown>Disposition générale.</unknown>"));
        var duplicate = await ReadGovernmentArchive(stock,
            GovernmentStructure($"<LIEN_ART id=\"{ArticleId}\"/><LIEN_ART id=\"{ArticleId}\"/>"), version, appointment);
        var unknownStructure = await ReadGovernmentArchive(stock,
            GovernmentStructure($"<LIEN_ART id=\"{ArticleId}\"/><unknown/>"), version, appointment);
        var omittedPath = ArticlePath.Replace(ArticleId, OmittedArticleId, StringComparison.Ordinal);
        var repeatedArticle = await ReadGovernmentArchive(stock, GovernmentStructure(), version, appointment,
            Xml(omittedPath, $"<ARTICLE>{Meta(OmittedArticleId, omittedPath)}</ARTICLE>"),
            Article("DECRET", GovernmentTitle, PublicationClause, id: OmittedArticleId));
        Assert.DoesNotContain(repeatedArticle.ReplacedArticles ?? [], article => article.ArticleId == OmittedArticleId);

        foreach (var snapshot in new[] { missing, inconsistent, unknownContent, outsideContent, duplicate, unknownStructure, repeatedArticle })
        {
            var act = Assert.Single(snapshot.Acts);
            Assert.Equal(ArticleId, Assert.Single(act.Facts).ArticleId);
            Assert.Null(act.CompleteArticleIds);
            Assert.DoesNotContain(nameof(JorfAct.CompleteArticleIds), JsonSerializer.Serialize(act));
        }
    }

    [Fact]
    public async Task DailyGovernmentRegisterRequiresTheSignatureInTheDatedTitle()
    {
        var snapshot = await ReadGovernmentArchive(false, GovernmentStructure(),
            Version("DECRET", GovernmentTitle, signature: "2026-12-08"),
            Article("DECRET", GovernmentTitle, GovernmentAppointment, "2026-12-08"),
            Article("DECRET", GovernmentTitle, PublicationClause, "2026-12-08", OmittedArticleId));

        var act = Assert.Single(snapshot.Acts);
        Assert.Single(act.Facts);
        Assert.Null(act.CompleteArticleIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimeMinisterRegisterUsesTheHistoricalDateInTheSharedTitle(bool stock)
    {
        const string title = "Décret du 9 décembre 2026 portant nomination du Premier ministre";
        var snapshot = await ReadGovernmentArchive(stock, GovernmentStructure(),
            Version("DECRET", title, signature: InitialDate),
            Article("DECRET", title, "<p>M. Nestor IMAGINAIRE est nommé Premier ministre.</p>", signature: null),
            Article("DECRET", title, PublicationClause, signature: null, id: OmittedArticleId));

        var act = Assert.Single(snapshot.Acts);
        Assert.Equal(Signature, act.SignedAt);
        Assert.Equal("Premier ministre", Assert.Single(act.Facts).GovernmentRole);
        Assert.Equal(new[] { ArticleId, OmittedArticleId }, act.CompleteArticleIds);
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

    internal static byte[] AttributionArchive(string signer = AttributionHolder, string citationDirection = "source",
        string structureStart = InitialDate, string role = AttributionRole, string citedDate = "2026-12-08")
    {
        const string nor = "FICT2612099D";
        var title = $"Décret du 9 décembre 2026 relatif aux attributions de la {role}";
        var chronicle = $"""
            <META_TEXTE_CHRONICLE><CID>{TextId}</CID><NOR>{nor}</NOR>
              <DATE_PUBLI>{Publication}</DATE_PUBLI><DATE_TEXTE>{Signature}</DATE_TEXTE>
            </META_TEXTE_CHRONICLE>
            """;

        string ArticleLink(string start) =>
            $"""<LIEN_ART id="{ArticleId}" num="1" origine="JORF" etat="" debut="{start}" fin="{InitialDate}"/>""";

        return Archive(
            Entry($"jorf/global/{StructurePath}.xml", $"""
                <TEXTELR>{Meta(TextId, StructurePath, details: $"<META_SPEC>{chronicle}</META_SPEC>")}
                  <STRUCT>{ArticleLink(structureStart)}</STRUCT>
                </TEXTELR>
                """),
            Entry($"jorf/global/{VersionPath}.xml", $"""
                <TEXTE_VERSION>{Meta(TextId, VersionPath, details: $"""
                    <META_SPEC>{chronicle}<META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL>
                      <LIENS><LIEN typelien="CITATION" sens="{citationDirection}" naturetexte="DECRET"
                        cidtexte="{CitedDecree}" id="{CitedDecree}" datesignatexte="{citedDate}"/></LIENS>
                    </META_TEXTE_VERSION></META_SPEC>
                    """)}
                  <SIGNATAIRES><CONTENU><div><p>La {role},</p><p>{signer}</p></div></CONTENU></SIGNATAIRES>
                </TEXTE_VERSION>
                """),
            Entry($"jorf/global/{ArticlePath}.xml", $"""
                <ARTICLE>{Meta(ArticleId, ArticlePath, "Article", $"""
                    <META_SPEC><META_ARTICLE><NUM>1</NUM><TYPE>AUTONOME</TYPE>
                      <DATE_DEBUT>{InitialDate}</DATE_DEBUT><DATE_FIN>{InitialDate}</DATE_FIN>
                    </META_ARTICLE></META_SPEC>
                    """)}
                  <CONTEXTE><TEXTE cid="{TextId}" nature="DECRET" nor="{nor}" date_publi="{Publication}" date_signature="{Signature}">
                    <TITRE_TXT id_txt="{TextId}">{title}</TITRE_TXT>
                  </TEXTE></CONTEXTE>
                  <VERSIONS><VERSION etat="">{ArticleLink(InitialDate)}</VERSION></VERSIONS>
                  <BLOC_TEXTUEL><CONTENU><p>Mme {AttributionHolder}, {role}, traite des dossiers de démonstration.</p></CONTENU></BLOC_TEXTUEL>
                </ARTICLE>
                """));
    }

    internal static Task<JorfSnapshot> ReadAttributions(byte[] archive, string stockName = AttributionStock) =>
        new JorfConnector(new ArchiveClientFactory(archive, stockName), TimeProvider.System).ReadAttributionsAsync(CancellationToken.None);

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

    private static (string Path, byte[] Bytes) GovernmentStructure(string? links = null) => Xml(StructurePath, $"""
        <TEXTELR>{Meta(TextId, StructurePath, details: $"""
            <META_SPEC><META_TEXTE_CHRONICLE><CID>{TextId}</CID><DATE_PUBLI>{Publication}</DATE_PUBLI>
              <DATE_TEXTE>{Signature}</DATE_TEXTE></META_TEXTE_CHRONICLE></META_SPEC>
            """)}
          <STRUCT>{links ?? $"""<LIEN_ART id="{ArticleId}"/><LIEN_ART id="{OmittedArticleId}"/>"""}</STRUCT>
        </TEXTELR>
        """);

    private static (string Path, byte[] Bytes) Version(string nature, string title, string evidence = "", string signature = Signature) =>
        Xml(VersionPath, $"""
            <TEXTE_VERSION>{Meta(TextId, VersionPath, nature, $"""
                <META_SPEC>
                  <META_TEXTE_CHRONICLE><CID>{TextId}</CID><DATE_PUBLI>{Publication}</DATE_PUBLI>
                    <DATE_TEXTE>{signature}</DATE_TEXTE></META_TEXTE_CHRONICLE>
                  <META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL></META_TEXTE_VERSION>
                </META_SPEC>
                """)}
              {evidence}
            </TEXTE_VERSION>
            """);

    private static (string Path, byte[] Bytes) Article(string nature, string title, string content,
        string? signature = Signature, string id = ArticleId, string outsideContent = "")
    {
        var path = ArticlePath.Replace(ArticleId, id, StringComparison.Ordinal);
        var signatureAttribute = signature is null ? "" : $" date_signature=\"{signature}\"";
        return Xml(path, $"""
            <ARTICLE>{Meta(id, path, nature)}
              <CONTEXTE><TEXTE cid="{TextId}" nature="{nature}" date_publi="{Publication}"{signatureAttribute}>
                <TITRE_TXT id_txt="{TextId}">{title}</TITRE_TXT>
              </TEXTE></CONTEXTE>
              <BLOC_TEXTUEL><CONTENU>{content}</CONTENU></BLOC_TEXTUEL>{outsideContent}
            </ARTICLE>
            """);
    }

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

    internal static Task<JorfSnapshot> IncompleteDailyAct() => ReadGovernmentArchive(false,
        GovernmentStructure($"""<LIEN_ART id="{ArticleId}"/><LIEN_ART id="{OmittedArticleId}"/><LIEN_ART id="JORFARTI000000000009"/>"""),
        Version("DECRET", GovernmentTitle), Article("DECRET", GovernmentTitle, GovernmentAppointment),
        Article("DECRET", GovernmentTitle, "<p>Le présent décret sera publié au Journal officiel.</p>", id: OmittedArticleId));

    internal static (IHttpClientFactory Clients, string Filename) GovernmentTimingStock(bool later = false,
        bool omit = false, bool mention = false, bool samePassages = false, bool relative = false)
    {
        var filename = later ? "Freemium_jorf_global_20261211-114907.tar.gz" : "Freemium_jorf_global_20261210-080000.tar.gz";
        var entries = new List<(string Path, byte[] Bytes)>
        {
            GovernmentStructure(omit ? $"<LIEN_ART id=\"{ArticleId}\"/>" : null),
            Version("DECRET", GovernmentTitle), Article("DECRET", GovernmentTitle, GovernmentAppointment)
        };
        if (!omit)
            entries.Add(Article("DECRET", GovernmentTitle,
                relative ? "<p>Les dispositions du présent décret prennent effet le lendemain de la notification à l’intéressé.</p>" :
                later && !samePassages || mention ? PublicationClause : "<p>Le présent décret sera publié au Journal officiel.</p>", id: OmittedArticleId));
        if (samePassages)
            entries.Reverse();
        return (new ArchiveClientFactory(Archive(entries.Select(entry =>
            (entry.Path[(Edition.Length + 1)..], entry.Bytes)).ToArray()), filename), filename);
    }

    private static Task<JorfSnapshot> ReadGovernmentArchive(bool stock, params (string Path, byte[] Bytes)[] entries) =>
        stock ? new JorfConnector(new ArchiveClientFactory(Archive(entries.Select(entry =>
                (entry.Path[(Edition.Length + 1)..], entry.Bytes)).ToArray()), AttributionStock), TimeProvider.System)
            .ReadStockAsync(AttributionStock, recent: false, CancellationToken.None)
        : ReadArchive(Archive(entries));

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

    private sealed class ArchiveClientFactory(byte[] archive, string? stockName = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ArchiveHandler(archive, stockName));
    }

    private sealed class ArchiveHandler(byte[] archive, string? stockName) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri;
            var response = new HttpResponseMessage { RequestMessage = request };
            if (stockName is not null && url != JorfConnector.ExportBaseUrl && url != JorfConnector.ExportBaseUrl + stockName)
            {
                response.StatusCode = System.Net.HttpStatusCode.NotFound;
                return Task.FromResult(response);
            }

            response.Content = stockName is not null && url == JorfConnector.ExportBaseUrl
                ? new StringContent($"""
                    <a href="Freemium_jorf_global_20261110-114907.tar.gz">Stock précédent</a>
                    <a href="{stockName}">Stock courant</a>
                    <a href="JORF_20261211-114907.tar.gz">Édition quotidienne</a>
                    """)
                : new ByteArrayContent(archive);
            return Task.FromResult(response);
        }
    }
}
