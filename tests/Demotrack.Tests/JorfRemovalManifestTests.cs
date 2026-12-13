using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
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

    [Fact]
    public async Task StockCapturesTheExactCompoundAuthorityWithoutAddingAnAnalysisArticle()
    {
        const string text = "JORFTEXT000049246220";
        const string article = "JORFARTI000049246226";
        const string role = "secrétaire d'État auprès du ministre de l'intérieur et des outre-mer et du ministre " +
            "de la transition écologique et de la cohésion des territoires, chargée de la ville, et auprès du ministre " +
            "de l'intérieur et des outre-mer, chargée de la citoyenneté";

        var archive = AttributionEntries("Attributions").Concat(AttributionEntries("SingleOffice")).ToArray();
        var captured = await ReadAttributionStock(archive);
        var proof = Assert.Single(captured.AttributionProofs!);
        Assert.Equal((text, article, "Sabrina Agresti-Roubache", role),
            (proof.TextId, proof.ArticleId, proof.PersonName, proof.AuthorityRole));
        Assert.Equal(new DateOnly(2024, 3, 6), proof.SignedAt);
        Assert.Equal(new DateOnly(2024, 3, 8), proof.PublishedAt);
        Assert.Equal($"I. - Mme Sabrina AGRESTI-ROUBACHE, {role}, traite par délégation du ministre de l'intérieur " +
            "et des outre-mer, les questions relatives à la citoyenneté.", proof.ArticleExcerpt);
        Assert.Equal($"jorf/global/article/JORF/ARTI/00/00/49/24/62/{article}.xml :: /ARTICLE/BLOC_TEXTUEL/CONTENU, segment 1 ({article})",
            proof.ArticleLocator);
        Assert.Equal($"La {role},\nSabrina Agresti-Roubache", proof.SignatureExcerpt);
        Assert.EndsWith($"/TEXTE_VERSION/SIGNATAIRES/CONTENU/div[6] ({text})", proof.SignatureLocator);
        Assert.EndsWith($"/TEXTELR/STRUCT/LIEN_ART[1] ({text})", proof.StructureLocator);
        Assert.Equal(5, proof.SourceCitations.Length);
        var nomination = Assert.Single(proof.SourceCitations, citation => citation.TextId == "JORFTEXT000049111524");
        Assert.Equal(new DateOnly(2024, 2, 8), nomination.SignedAt);
        Assert.EndsWith($"/META/META_SPEC/META_TEXTE_VERSION/LIENS/LIEN[5] ({text})", nomination.Locator);
        Assert.Empty(captured.Acts);
        Assert.Empty(captured.MeasureArticles!);
        Assert.Equal(35, captured.AnalysisVersion);

        var snapshot = JorfAttributionObservations.BuildSnapshot(captured);
        Assert.Equal("jorf-attributions", snapshot.Source);
        Assert.Equal(captured.EditionOrder, snapshot.EditionOrder);
        Assert.Equal(captured.Document.Sha256, snapshot.Document.Sha256);
        Assert.Equal(1, snapshot.Received);
        var attestation = Assert.IsType<OfficialHolderAttestationObservation>(Assert.Single(snapshot.Observations));
        Assert.Equal((text, article, role), (attestation.TextId, attestation.ArticleId, attestation.AuthorityRole));
        Assert.Equal(proof.PublishedAt, attestation.Evidence.ObservedOn);
        Assert.Equal(proof.ArticleLocator, attestation.Evidence.Locator);
        Assert.Contains($"https://www.legifrance.gouv.fr/jorf/article_jo/{article}", attestation.Evidence.References);
        Assert.Equal([new ObservationWithdrawalKey("document", text), new("document", article)],
            attestation.Evidence.WithdrawalKeys!);
        Assert.Equal(proof.SourceCitations, attestation.Citations);

        var roundTrip = JsonSerializer.Deserialize<JorfSnapshot>(JsonSerializer.Serialize(captured));
        Assert.Equal(proof.SourceCitations, Assert.Single(roundTrip!.AttributionProofs!).SourceCitations);
        var legacy = await ReadAttributionStock(archive, captureAttributionProofs: false);
        Assert.Null(legacy.AttributionProofs);
        Assert.DoesNotContain("AttributionProofs", JsonSerializer.Serialize(legacy));
        Assert.Throws<InvalidDataException>(() => JorfAttributionObservations.BuildSnapshot(legacy));
    }

    [Fact]
    public async Task CompleteStockWithNoCompoundAuthorityCanPublishAnEmptySnapshot()
    {
        var captured = await ReadAttributionStock(AttributionEntries("SingleOffice"));
        var snapshot = JorfAttributionObservations.BuildSnapshot(captured);
        Assert.Empty(snapshot.Observations);
        Assert.Equal(0, snapshot.Received);
        Assert.Empty(snapshot.MinimumCoverage);
    }

    [Theory]
    [InlineData("version", "typelien=\"CITATION\"", "typelien=\"MODIFICATION\"")]
    [InlineData("version", "sens=\"source\"", "sens=\"cible\"")]
    [InlineData("version", "<p>Sabrina Agresti-Roubache</p>", "<p>Sabrina Agresti-Roubache</p><p>Jeanne Durand</p>")]
    [InlineData("article", "Mme Sabrina AGRESTI-ROUBACHE,", "Mme Jeanne DURAND,")]
    [InlineData("article", "traite par délégation", "et Mme Jeanne DURAND traitent par délégation")]
    [InlineData("article", "traite par délégation", "et Jeanne DURAND traitent par délégation")]
    [InlineData("article", "chargée de la citoyenneté, traite", "chargée de la santé, traite")]
    [InlineData("article", "date_signature=\"2024-03-06\"", "date_signature=\"2024-03-05\"")]
    [InlineData("structure", "JORFARTI000049246226", "JORFARTI000049246230")]
    [InlineData("article", "</CONTENU>\n</BLOC_TEXTUEL>", "</CONTENU><CONTENU><p>Autre disposition.</p></CONTENU></BLOC_TEXTUEL>")]
    [InlineData("article", "id_txt=\"LEGITEXT000049247852\"", "id_txt=\"JORFTEXT000049247852\"")]
    [InlineData("article", "<TYPE>AUTONOME</TYPE>", "<TYPE>Section</TYPE>")]
    [InlineData("article", "<NATURE>Article</NATURE>", "<NATURE>Section</NATURE>")]
    [InlineData("version", "<NATURE>DECRET</NATURE>", "<NATURE>DECRET</NATURE><NATURE>LOI</NATURE>")]
    [InlineData("structure", "<NATURE>DECRET</NATURE>", "<NATURE>DECRET</NATURE><NATURE>LOI</NATURE>")]
    [InlineData("article", "II. - Par délégation", "II. - MME Jeanne DURAND agit par délégation")]
    [InlineData("article", "<VERSION etat=\"\">", "<VERSION etat=\"ABROGE\">")]
    [InlineData("article", "etat=\"\" fin=", "etat=\"ABROGE\" fin=")]
    [InlineData("structure", "etat=\"\" fin=\"2999-01-01\" id=\"JORFARTI000049246226\"",
        "etat=\"ABROGE\" fin=\"2999-01-01\" id=\"JORFARTI000049246226\"")]
    [InlineData("version", "</META_TEXTE_VERSION>",
        "</META_TEXTE_VERSION><META_TEXTE_VERSION><TITREFULL>Décret rectificatif</TITREFULL></META_TEXTE_VERSION>")]
    public async Task StockAbstainsWhenThePublisherEvidenceDoesNotEstablishTheSameCompoundAuthority(
        string part, string original, string replacement)
    {
        Assert.Empty((await ReadAttributionStock(AttributionEntries("Attributions", part, original, replacement)))
            .AttributionProofs!);
    }

    [Theory]
    [InlineData("", ", et auprès du ministre de l'intérieur et des outre-mer")]
    [InlineData(", chargée de la ville", ", et auprès du")]
    [InlineData(", chargée de la ville", ", et auprès du ministre de l'intérieur et des outre-mer, chargée de la")]
    [InlineData(", chargée de la ville", ", et auprès du ministre de l'intérieur et des outre-mer, chargée de la citoyenneté et de la")]
    public async Task StockRequiresEachPartOfTheAuthorityToAssignACompleteOffice(
        string firstResponsibility, string secondOffice)
    {
        var archive = AttributionEntries("Attributions").Select(entry => (entry.Item1,
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(entry.Item2)
                .Replace(", chargée de la ville", firstResponsibility, StringComparison.Ordinal)
                .Replace(", et auprès du ministre de l'intérieur et des outre-mer, chargée de la citoyenneté",
                    secondOffice, StringComparison.Ordinal)))).ToArray();

        Assert.Empty((await ReadAttributionStock(archive)).AttributionProofs!);
    }

    [Theory]
    [InlineData("version", " relatif aux attributions ", " rectificatif relatif aux attributions ", false)]
    [InlineData("version", " relatif aux attributions ", " rectificatif relatif aux attributions ", true)]
    [InlineData("article", "nature=\"DECRET\"", "nature=\"LOI\"", false)]
    [InlineData("structure", "<DATE_PUBLI>2024-03-08</DATE_PUBLI>", "<DATE_PUBLI>2026-12-01</DATE_PUBLI>", true)]
    public async Task StockAbstainsForRepeatedWitnessEntriesEvenWhenOnlyOneQualifies(
        string part, string original, string replacement, bool duplicateFirst)
    {
        var index = part switch { "article" => 0, "structure" => 1, _ => 2 };
        var originalEntries = AttributionEntries("Attributions");
        var duplicate = AttributionEntries("Attributions", part, original, replacement)[index];
        var archive = duplicateFirst ? originalEntries.Prepend(duplicate) : originalEntries.Append(duplicate);

        Assert.Empty((await ReadAttributionStock(archive.ToArray())).AttributionProofs!);
    }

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
            Assert.StartsWith($"rules:35:stock:1990-2026:articles:{baseId:D}:", patch.Document.Version);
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
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task GovernmentAnalysisKeepsOnlyProvenSilenceOfTheWholeAct(bool includeExecution, bool mentionsEffectiveDate)
    {
        const string executionId = "JORFARTI000000000003";
        const string title = "Décret du 9 décembre 2026 relatif à la composition du Gouvernement";
        const string heading = "Sont nommés membres du Gouvernement :";
        const string nomination = "Mme Léa ROBIN, ministre de la culture.";
        const string cessation = "Il est mis fin aux fonctions de M. Camille MOREL, ministre de la culture.";
        const string structurePath = $"texte/struct/JORF/TEXT/{TextId}.xml";
        const string versionPath = $"texte/version/JORF/TEXT/{TextId}.xml";
        const string chronicle = $"""
            <META_TEXTE_CHRONICLE><CID>{TextId}</CID><DATE_PUBLI>2026-12-10</DATE_PUBLI>
              <DATE_TEXTE>2026-12-09</DATE_TEXTE></META_TEXTE_CHRONICLE>
            """;
        var execution = mentionsEffectiveDate ? "Le présent décret prend effet le 10 décembre 2026."
            : "Le présent décret sera publié au Journal officiel de la République française.";
        var entries = new List<(string, byte[])>
        {
            Xml(structurePath, $"""
                <TEXTELR>{Meta(TextId, structurePath, chronicle)}
                  <STRUCT><LIEN_ART id="{ArticleId}"/><LIEN_ART id="{executionId}"/></STRUCT>
                </TEXTELR>
                """),
            Xml(versionPath, $"""
                <TEXTE_VERSION>{Meta(TextId, versionPath, chronicle + $"<META_TEXTE_VERSION><TITREFULL>{title}</TITREFULL></META_TEXTE_VERSION>")}</TEXTE_VERSION>
                """),
            Article(ArticleId, $"<p>{heading}</p><p>{nomination}</p><p>{cessation}</p>")
        };
        if (includeExecution)
            entries.Add(Article(executionId, $"<p>{execution}</p>"));

        var connector = new JorfConnector(new ArchiveClientFactory(Gzip(Tar(entries.ToArray()))), TimeProvider.System);
        var edition = new JorfStockEdition($"Freemium_jorf_global_{Edition}.tar.gz", new DateTime(2026, 12, 10));
        var captured = await connector.ReadFullStockAsync(CancellationToken.None, edition);
        var act = Assert.Single(captured.Acts);
        Assert.Empty(act.Facts);
        Assert.Equal(includeExecution ? [ArticleId, executionId] : new[] { ArticleId },
            captured.MeasureArticles!.Select(article => article.ArticleId));
        Assert.All(captured.MeasureArticles!, article => Assert.Equal(JorfConnector.GovernmentMeasureKind, article.Kind));
        var appointmentArticle = captured.MeasureArticles![0];
        Assert.Equal([heading, nomination, cessation], appointmentArticle.Segments);
        if (includeExecution)
            Assert.Equal([execution], captured.MeasureArticles[1].Segments);

        var facts = JorfConnector.ReadMeasureResponse(appointmentArticle, $$"""
            {"facts":[
              {"article":"{{ArticleId}}","kind":"nomination","name":"Léa ROBIN","role":"ministre de la culture",
               "effective_at":null,"segment":2,"scope_segment":1,"scope_end_segment":null},
              {"article":"{{ArticleId}}","kind":"fin_fonctions","name":"Camille MOREL","role":"ministre de la culture",
               "effective_at":null,"segment":3,"scope_segment":null,"scope_end_segment":null}]}
            """);
        var selected = JorfArchiveMeasures.SelectStockArticles(captured, Guid.NewGuid(), [ArticleId]);
        var patch = JorfObservations.BuildSnapshot(selected with { Acts = [JorfArchiveMeasures.AddMeasureFacts(act, facts)] },
            CancellationToken.None);
        var silent = includeExecution && !mentionsEffectiveDate;
        Assert.Collection(patch.Observations.OfType<NominalDecisionObservation>(), appointed =>
        {
            Assert.Equal(silent, appointed.GovernmentActSilent);
            Assert.Equal(silent ? [ArticleId, executionId] : null, appointed.GovernmentActArticleIds);
            Assert.Null(appointed.EffectiveOn);
        }, terminated =>
        {
            Assert.False(terminated.GovernmentActSilent);
            Assert.Null(terminated.GovernmentActArticleIds);
            Assert.Null(terminated.EffectiveOn);
        });
        Assert.Equal([ArticleId], Assert.IsType<string[]>(patch.JorfStockArticlesRequiringHistoricalKeys));

        static (string, byte[]) Xml(string path, string xml) => ("jorf/global/" + path, Encoding.UTF8.GetBytes(xml));
        static string Meta(string id, string path, string spec = "") => $"""
            <META><META_COMMUN><ID>{id}</ID><ORIGINE>JORF</ORIGINE><URL>{path}</URL><NATURE>DECRET</NATURE></META_COMMUN>
            <META_SPEC>{spec}</META_SPEC></META>
            """;
        static (string, byte[]) Article(string id, string body)
        {
            var path = $"article/JORF/ARTI/{id}.xml";
            return Xml(path, $"""
                <ARTICLE>{Meta(id, path)}
                  <CONTEXTE><TEXTE cid="{TextId}" nature="DECRET" date_publi="2026-12-10" date_signature="2026-12-09">
                    <TITRE_TXT id_txt="{TextId}">{title}</TITRE_TXT>
                  </TEXTE></CONTEXTE><BLOC_TEXTUEL><CONTENU>{body}</CONTENU></BLOC_TEXTUEL>
                </ARTICLE>
                """);
        }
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

    private static Task<JorfSnapshot> ReadAttributionStock((string, byte[])[] entries, bool captureAttributionProofs = true)
    {
        var edition = new JorfStockEdition("Freemium_jorf_global_20261108-140000.tar.gz", new DateTime(2026, 11, 8, 14, 0, 0));
        var connector = new JorfConnector(new ArchiveClientFactory(Gzip(Tar(entries))), TimeProvider.System);
        return connector.ReadFullStockAsync(CancellationToken.None, edition, captureAttributionProofs);
    }

    private static (string, byte[])[] AttributionEntries(
        string fixture, string? changedPart = null, string? original = null, string? replacement = null)
    {
        return new[] { "article", "structure", "version" }.Select(part =>
        {
            using var stream = typeof(JorfRemovalManifestTests).Assembly
                .GetManifestResourceStream($"Demotrack.Tests.Fixtures.JorfAttributions.{fixture}.{part}.xml")!;
            using var reader = new StreamReader(stream);
            var xml = reader.ReadToEnd();
            var path = XElement.Parse(xml).Element("META")!.Element("META_COMMUN")!.Element("URL")!.Value;
            if (part == changedPart)
            {
                Assert.Contains(original!, xml);
                xml = xml.Replace(original!, replacement, StringComparison.Ordinal);
            }
            return ("jorf/global/" + path, Encoding.UTF8.GetBytes(xml));
        }).ToArray();
    }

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
