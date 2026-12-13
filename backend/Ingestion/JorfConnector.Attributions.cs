using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record JorfAttributionSourceCitation(string TextId, DateOnly SignedAt, string Locator);

internal sealed record JorfAttributionProof(
    string TextId, string ArticleId, DateOnly SignedAt, DateOnly PublishedAt, string PersonName, string AuthorityRole,
    string ArticleExcerpt, string ArticleLocator, string SignatureExcerpt, string SignatureLocator,
    string StructureLocator, JorfAttributionSourceCitation[] SourceCitations);

internal sealed partial class JorfConnector
{
    private const string AttributionTitleMarker = " relatif aux attributions ";
    private const string InitialJorfDate = "2999-01-01";

    private enum AttributionEntry { Article, Structure, Version }

    private sealed class AttributionArchive
    {
        private readonly Dictionary<string, AttributionVersion> versions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AttributionStructure> structures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AttributionArticle> articles = new(StringComparer.Ordinal);
        private readonly Dictionary<long, ulong> seenEntries = [];
        private readonly HashSet<long> repeatedEntries = [];

        public void ObserveEntry(string id, AttributionEntry entry)
        {
            // JORF numbers cluster. Pack nearby IDs into one word while keeping sparse IDs bounded.
            var key = EntryKey(id, entry);
            var block = key / 64;
            var mask = 1UL << (int)(key % 64);
            var bits = seenEntries.GetValueOrDefault(block);
            if ((bits & mask) == 0)
                seenEntries[block] = bits | mask;
            else
                repeatedEntries.Add(key);
        }

        public void AddVersion(XElement version, XElement? details, string path, string id, DateOnly publishedAt)
        {
            if (ReadAttributionField(details, "TITREFULL") is not { Length: <= 700 } title ||
                !title.Contains(AttributionTitleMarker, StringComparison.OrdinalIgnoreCase) ||
                !HasAttributionCommonIdentity(version, id, "DECRET"))
            {
                return;
            }

            var metadata = AttributionMetadata(version);
            var chronicle = UniqueAttributionElement(metadata, "META_TEXTE_CHRONICLE");
            if (UniqueAttributionElement(metadata, "META_TEXTE_VERSION") is null ||
                ReadAttributionIdentity(chronicle, id, publishedAt) is not { } identity)
            {
                return;
            }

            var titleOffice = AttributionTitle().Match(CabinetTextTypography(title));
            if (!titleOffice.Success || ParseFrenchDate(titleOffice.Groups["date"].Value.ToLowerInvariant()) != identity.SignedAt)
                return;

            var role = titleOffice.Groups["role"].Value;
            var feminine = titleOffice.Groups["article"].Value.Equals("de la", StringComparison.OrdinalIgnoreCase);
            if (!HasDistinctAttributionFunctions(role, feminine))
                return;

            var signature = ReadAttributionSignature(version, path, id, feminine, role);
            var citations = ReadAttributionSourceCitations(details!, path, identity);
            if (signature is not null && citations.Length > 0)
                versions.TryAdd(id, new AttributionVersion(identity, title, role, feminine, signature, citations));
        }

        public void AddStructure(string id, string path, XElement structure, PublicationWindow window)
        {
            var chronicle = UniqueAttributionElement(AttributionMetadata(structure), "META_TEXTE_CHRONICLE");
            if (!HasAttributionCommonIdentity(structure, id, "DECRET") ||
                ParsePublication(ReadAttributionField(chronicle, "DATE_PUBLI"), window) is not { } publishedAt ||
                ReadAttributionIdentity(chronicle, id, publishedAt) is not { } identity)
            {
                return;
            }

            AttributionStructure? firstArticle = null;
            var position = 0;
            foreach (var link in structure.Element("STRUCT")!.Elements("LIEN_ART"))
            {
                position++;
                if (Attribute(link, "num") != "1")
                    continue;

                if (firstArticle is not null || Attribute(link, "id") is not { } articleId || !IsArticleId(articleId) ||
                    !IsInitialJorfArticleLink(link, articleId))
                {
                    return;
                }

                firstArticle = new AttributionStructure(identity, articleId, path, position);
            }

            if (firstArticle is { } pointer)
                structures.Add(id, pointer);
        }

        public void AddArticle(XElement xml, ArticleStatements article)
        {
            if (article is not { Nature: "DECRET", Nor: { } nor, PublisherSignedAt: { } signedAt,
                MeasureArticle: { Title: { Length: <= 700 } title, Segments: [var excerpt, ..] } measure } ||
                !title.Contains(AttributionTitleMarker, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var metadata = UniqueAttributionElement(AttributionMetadata(xml), "META_ARTICLE");
            var text = UniqueAttributionElement(UniqueAttributionElement(xml, "CONTEXTE"), "TEXTE");
            if (!HasAttributionCommonIdentity(xml, measure.ArticleId, "Article") ||
                ReadAttributionField(metadata, "NUM") != "1" || ReadAttributionField(metadata, "TYPE") != "AUTONOME" ||
                ReadAttributionField(metadata, "DATE_DEBUT") != InitialJorfDate ||
                ReadAttributionField(metadata, "DATE_FIN") != InitialJorfDate ||
                text is null || ReadCabinetArticleTitle(text, article.TextId) is not { Length: > 0 } articleTitle ||
                !SameCabinetText(articleTitle, title) ||
                UniqueAttributionElement(UniqueAttributionElement(xml, "BLOC_TEXTUEL"), "CONTENU") is null ||
                !HasInitialJorfArticleVersion(xml, measure.ArticleId) ||
                AttributionSubject().Count(excerpt) != 1 ||
                measure.Segments.Skip(1).Any(segment => AttributionSubject().IsMatch(segment)))
            {
                return;
            }

            var identity = new AttributionIdentity(article.TextId, nor, signedAt, article.PublishedAt);
            articles.Add(measure.ArticleId, new AttributionArticle(identity, title, excerpt, measure.Path));
        }

        public JorfAttributionProof[] ReadProofs(CancellationToken cancellationToken)
        {
            var proofs = new List<JorfAttributionProof>();
            foreach (var (id, version) in versions.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!structures.TryGetValue(id, out var structure) || structure.Identity != version.Identity ||
                    !articles.TryGetValue(structure.ArticleId, out var article) || article.Identity != version.Identity ||
                    !SameCabinetText(article.Title, version.Title) ||
                    repeatedEntries.Contains(EntryKey(id, AttributionEntry.Version)) ||
                    repeatedEntries.Contains(EntryKey(id, AttributionEntry.Structure)) ||
                    repeatedEntries.Contains(EntryKey(structure.ArticleId, AttributionEntry.Article)))
                {
                    continue;
                }

                var (name, signatureExcerpt, signatureLocator) = version.Signature;
                var subject = CabinetTextTypography($"{(version.Feminine ? "Mme" : "M.")} {name}, {version.Role},") + " ";
                var statement = AttributionArticlePart().Replace(CabinetTextTypography(article.Excerpt), "");
                if (!statement.StartsWith(subject, StringComparison.OrdinalIgnoreCase) ||
                    !AttributionAction().IsMatch(statement.AsSpan(subject.Length)))
                {
                    continue;
                }

                var structureLocator = $"{structure.Path} :: /TEXTELR/STRUCT/LIEN_ART[{structure.Position}] ({id})";
                proofs.Add(new JorfAttributionProof(id, structure.ArticleId, version.Identity.SignedAt, version.Identity.PublishedAt,
                    name, version.Role, article.Excerpt, ArticleLocator(article.Path, structure.ArticleId, 0), signatureExcerpt,
                    signatureLocator, structureLocator, version.Citations));
            }

            return proofs.ToArray();
        }

        private static long EntryKey(string id, AttributionEntry entry) => NumericId(id) * 3 + (int)entry;
    }

    private static XElement? AttributionMetadata(XElement xml) =>
        UniqueAttributionElement(UniqueAttributionElement(xml, "META"), "META_SPEC");

    private static bool HasAttributionCommonIdentity(XElement xml, string id, string nature)
    {
        var common = UniqueAttributionElement(UniqueAttributionElement(xml, "META"), "META_COMMUN");
        return ReadAttributionField(common, "ID") == id && ReadAttributionField(common, "ORIGINE") == "JORF" &&
            ReadAttributionField(common, "NATURE") == nature && ReadAttributionField(common, "URL") is not null;
    }

    private static XElement? UniqueAttributionElement(XElement? parent, string name) =>
        parent?.Element(name) is { } element && !element.ElementsAfterSelf(name).Any() ? element : null;

    private static AttributionIdentity? ReadAttributionIdentity(XElement? chronicle, string id, DateOnly publishedAt) =>
        ReadAttributionField(chronicle, "CID") == id && ReadAttributionField(chronicle, "NOR") is { } nor &&
        ReadAttributionField(chronicle, "DATE_PUBLI") is not null &&
        ParseDate(ReadAttributionField(chronicle, "DATE_TEXTE")) is { } signedAt && signedAt <= publishedAt
            ? new AttributionIdentity(id, nor, signedAt, publishedAt) : null;

    private static string? ReadAttributionField(XElement? parent, string name) =>
        UniqueAttributionElement(parent, name) is { HasElements: false }
            ? Field(parent, name) : null;

    private static bool IsInitialJorfArticleLink(XElement link, string id) =>
        Attribute(link, "id") == id && Attribute(link, "origine") == "JORF" && Attribute(link, "num") == "1" &&
        (string?)link.Attribute("etat") == "" && Attribute(link, "debut") == InitialJorfDate &&
        Attribute(link, "fin") == InitialJorfDate && !link.HasElements && string.IsNullOrWhiteSpace(link.Value);

    private static bool HasInitialJorfArticleVersion(XElement article, string id)
    {
        var versions = UniqueAttributionElement(article, "VERSIONS");
        var originals = versions?.Elements("VERSION").Elements("LIEN_ART")
            .Where(link => Attribute(link, "origine") != "LEGI" ||
                !ConsolidatedArticleId().IsMatch(Attribute(link, "id") ?? ""))
            .Take(2).ToArray();
        return originals is [var original] && (string?)original.Parent?.Attribute("etat") == "" &&
            IsInitialJorfArticleLink(original, id);
    }

    private static bool HasDistinctAttributionFunctions(string role, bool feminine)
    {
        const string supervision = " auprès ";
        if (role.Split(", et auprès ", StringSplitOptions.None) is not [var first, var second])
            return false;

        var index = first.IndexOf(supervision, StringComparison.OrdinalIgnoreCase);
        if (index <= 0)
            return false;

        var secondOffice = first[..(index + supervision.Length)] + second;
        return !SameCabinetText(first, secondOffice) &&
            HasAttributionResponsibility(first, feminine, index) && HasAttributionResponsibility(secondOffice, feminine, index);
    }

    private static bool HasAttributionResponsibility(string office, bool feminine, int gradeLength) =>
        ReadCabinetPortfolio(office, feminine) is { } portfolio && portfolio.Length > gradeLength &&
        AttributionResponsibility().IsMatch(portfolio.AsSpan(gradeLength));

    private static AttributionSignature? ReadAttributionSignature(
        XElement version, string path, string id, bool feminine, string role)
    {
        var signatures = version.Elements("SIGNATAIRES").Take(2).ToArray();
        if (signatures is not [var section] || section.Elements().ToArray() is not [var content] || content.Name != "CONTENU")
            return null;

        var heading = $"{(feminine ? "La" : "Le")} {role},";
        AttributionSignature? result = null;
        var position = 0;
        foreach (var group in content.Elements("div"))
        {
            position++;
            if (Field(group, "p") is not { } roleExcerpt || !SameCabinetText(roleExcerpt, heading))
                continue;

            if (result is not null || group.Elements().ToArray() is not [var declaration, var holder] ||
                declaration.Name != "p" || holder.Name != "p" || ArticleLines(group) is not [var signatureRole, var name] ||
                !SameCabinetText(signatureRole, heading) || name.Length > 200 ||
                !CabinetSignatureName().IsMatch(MeasureExcerpt(name)) || CabinetInstitutionalName().IsMatch(name))
            {
                return null;
            }

            var locator = $"{path} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU/div[{position}] ({id})";
            result = new AttributionSignature(name, $"{signatureRole}\n{name}", locator);
        }

        return result;
    }

    private static JorfAttributionSourceCitation[] ReadAttributionSourceCitations(
        XElement details, string path, AttributionIdentity identity)
    {
        var containers = details.Elements("LIENS").Take(2).ToArray();
        if (containers is not [var links])
            return [];

        var citations = new List<JorfAttributionSourceCitation>();
        var position = 0;
        foreach (var link in links.Elements("LIEN"))
        {
            position++;
            if (Attribute(link, "typelien") != "CITATION" || Attribute(link, "sens") != "source" ||
                Attribute(link, "naturetexte") != "DECRET" || Attribute(link, "cidtexte") is not { } textId ||
                textId == identity.TextId || !TextId().IsMatch(textId) || Attribute(link, "id") != textId ||
                ParseDate(Attribute(link, "datesignatexte")) is not { } date || date > identity.SignedAt)
            {
                continue;
            }

            var locator = $"{path} :: /TEXTE_VERSION/META/META_SPEC/META_TEXTE_VERSION/LIENS/LIEN[{position}] ({identity.TextId})";
            citations.Add(new JorfAttributionSourceCitation(textId, date, locator));
        }

        return citations.GroupBy(citation => citation.TextId, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    private readonly record struct AttributionIdentity(string TextId, string Nor, DateOnly SignedAt, DateOnly PublishedAt);
    private sealed record AttributionVersion(AttributionIdentity Identity, string Title, string Role, bool Feminine,
        AttributionSignature Signature, JorfAttributionSourceCitation[] Citations);
    private readonly record struct AttributionStructure(AttributionIdentity Identity, string ArticleId, string Path, int Position);
    private sealed record AttributionArticle(AttributionIdentity Identity, string Title, string Excerpt, string Path);
    private sealed record AttributionSignature(string Name, string Excerpt, string Locator);

    [GeneratedRegex(@"\ADécret(?: n° *[0-9]+-[0-9]+)? du (?<date>" + CalendarDatePattern +
        @") relatif aux attributions (?<article>de la|du) (?<role>[^.;:]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributionTitle();

    [GeneratedRegex(@"\A[IVXLCDM]+\. *[-–] *", RegexOptions.CultureInvariant)]
    private static partial Regex AttributionArticlePart();

    [GeneratedRegex(@"\ALEGIARTI[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ConsolidatedArticleId();

    [GeneratedRegex(@"\A chargé[e]? " + IndependentCabinetDomain + @"(?:.*\b" + IndependentCabinetDomainWord + @")?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AttributionResponsibility();

    [GeneratedRegex(@"\b(?:M\.|Mme\b|Mlle\b|Monsieur\b|Madame\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributionSubject();

    [GeneratedRegex(@"\A(?:traite|exerce|connaît|est chargé(?:e)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributionAction();
}
