using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed record JorfAttributionSourceCitation(string TextId, DateOnly SignedAt, string Locator);

internal sealed record JorfAttributionProof(
    string TextId, string ArticleId, DateOnly SignedAt, DateOnly PublishedAt, string PersonName, string AuthorityRole,
    string ArticleExcerpt, string ArticleLocator, string SignatureExcerpt, string SignatureLocator,
    string StructureLocator, JorfAttributionSourceCitation[] SourceCitations, string Title, string[] AppointmentRoles);

internal sealed partial class JorfConnector
{
    private const string AttributionTitleMarker = " relatif aux attributions ";
    private const string InitialJorfDate = "2999-01-01";
    private enum AttributionEntry { Article, Structure, Version }

    internal static bool HasValidAttributionIdentifiers(JorfAttributionProof proof) =>
        proof.TextId is { } textId && TextId().IsMatch(textId) &&
        proof.ArticleId is { } articleId && ArticleId().IsMatch(articleId) &&
        proof.SourceCitations.All(citation => citation.TextId is { } citedTextId && TextId().IsMatch(citedTextId));

    private sealed class AttributionArchive(PublicationWindow window, StockRetention retention)
    {
        private readonly Dictionary<long, AttributionVersion> versions = [];
        private readonly Dictionary<long, AttributionStructure> structures = [];
        private readonly Dictionary<long, AttributionArticle> articles = [];
        private readonly Dictionary<long, ulong> seen = [];
        private readonly HashSet<long> repeated = [];

        public void ObserveVersion(XElement xml, XElement common, string id, string path)
        {
            if (!Observe(id, AttributionEntry.Version) || Field(common, "NATURE") != "DECRET")
                return;

            var specification = Unique(common.Parent, "META_SPEC");
            var details = Unique(specification, "META_TEXTE_VERSION");
            if (Leaf(details, "TITREFULL") is not { Length: <= 700 } title ||
                !title.Contains(AttributionTitleMarker, StringComparison.OrdinalIgnoreCase) ||
                !HasCommonIdentity(xml, common, "DECRET") ||
                ReadIdentity(specification, id, window) is not { } identity ||
                ReadOffice(title, identity.SignedAt, out var feminine, out var appointmentRoles) is not { } role ||
                ReadAttributionSignature(xml, path, id, role, feminine) is not { } signature)
                return;

            var citations = ReadAttributionCitations(details, path, identity, retention);
            if (citations.Length == 0)
                return;

            retention.Add(480 + 2L * (title.Length + role.Length + identity.Nor.Length +
                signature.Name.Length + signature.Excerpt.Length + signature.Locator.Length +
                appointmentRoles.Sum(appointmentRole => appointmentRole.Length)));
            versions.Add(NumericId(id), new AttributionVersion(identity, title, role, feminine, signature, citations, appointmentRoles));
        }

        public void ObserveStructure(XElement xml, XElement common, string id, string path)
        {
            if (!Observe(id, AttributionEntry.Structure) || !HasCommonIdentity(xml, common, "DECRET") ||
                ReadIdentity(Unique(common.Parent, "META_SPEC"), id, window) is not { } identity ||
                Unique(xml, "STRUCT") is not { } structure)
                return;

            var firstArticles = structure.Elements("LIEN_ART").Select((link, index) => (link, index))
                .Where(entry => Attribute(entry.link, "num") == "1").Take(2).ToArray();
            if (firstArticles is not [var first] || Attribute(first.link, "id") is not { } articleId ||
                !ArticleId().IsMatch(articleId) || !InitialArticleLink(first.link, articleId))
                return;

            retention.Add(240 + 2L * (path.Length + identity.Nor.Length));
            structures.Add(NumericId(id), new AttributionStructure(identity, articleId, path, first.index + 1));
        }

        public void ObserveArticle(XElement xml, XElement common, string id, string path)
        {
            if (!Observe(id, AttributionEntry.Article) ||
                Unique(Unique(xml, "CONTEXTE"), "TEXTE") is not { } context || Attribute(context, "nature") != "DECRET" ||
                Attribute(context, "cid") is not { } textId || !TextId().IsMatch(textId) ||
                Attribute(context, "nor") is not { } nor ||
                ParsePublication(Attribute(context, "date_publi"), window) is not { } publication ||
                ParseDate(Attribute(context, "date_signature")) is not { } signedAt || signedAt > publication)
                return;

            var titles = context.Elements("TITRE_TXT").Where(title => !IsConsolidatedId(Attribute(title, "id_txt"), "LEGITEXT"))
                .Take(2).ToArray();
            if (titles is not [var original] || Attribute(original, "id_txt") != textId || original.HasElements ||
                original.Value.Trim() is not { Length: <= 700 } title || !title.Contains(AttributionTitleMarker, StringComparison.OrdinalIgnoreCase) ||
                !HasCommonIdentity(xml, common, "Article") || !HasInitialArticleVersion(xml, common, id) ||
                Unique(Unique(xml, "BLOC_TEXTUEL"), "CONTENU") is not { } content ||
                ArticleLines(content) is not [var excerpt, .. var following] || following.Any(OtherCabinetSubject().IsMatch))
                return;

            retention.Add(256 + 2L * (title.Length + nor.Length + excerpt.Length + path.Length));
            articles.Add(NumericId(id), new AttributionArticle(new AttributionIdentity(textId, nor, signedAt, publication),
                title, excerpt, path));
        }

        public JorfAttributionProof[] ReadProofs(CancellationToken cancellationToken)
        {
            var proofs = new List<JorfAttributionProof>();
            foreach (var (key, version) in versions.OrderBy(entry => entry.Key))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (id, _, signedAt, publishedAt) = version.Identity;
                if (!structures.TryGetValue(key, out var structure) || structure.Identity != version.Identity ||
                    !articles.TryGetValue(NumericId(structure.ArticleId), out var article) || article.Identity != version.Identity ||
                    !AttributionText(article.Title).Equals(AttributionText(version.Title), StringComparison.OrdinalIgnoreCase) ||
                    repeated.Contains(EntryKey(id, AttributionEntry.Version)) || repeated.Contains(EntryKey(id, AttributionEntry.Structure)) ||
                    repeated.Contains(EntryKey(structure.ArticleId, AttributionEntry.Article)) ||
                    !MatchesAttributionSubject(article.Excerpt, version))
                    continue;

                var (name, signature, signatureLocator) = version.Signature;
                retention.Add(392 + 2L * (structure.Path.Length + article.Path.Length));
                var structureLocator = $"{structure.Path} :: /TEXTELR/STRUCT/LIEN_ART[{structure.Position}] ({id})";
                proofs.Add(new JorfAttributionProof(id, structure.ArticleId, signedAt, publishedAt, name, version.Role,
                    article.Excerpt, ArticleLocator(article.Path, structure.ArticleId, 0), signature, signatureLocator,
                    structureLocator, version.Citations, version.Title, version.AppointmentRoles));
            }

            return proofs.ToArray();
        }

        private bool Observe(string id, AttributionEntry entry)
        {
            // Track even entries that do not qualify. Nearby provider IDs share a word.
            var key = EntryKey(id, entry);
            var block = key / 64;
            var bit = 1UL << (int)(key % 64);
            if (!seen.TryGetValue(block, out var bits))
                retention.Add(48);

            if ((bits & bit) == 0)
            {
                seen[block] = bits | bit;
                return true;
            }

            if (repeated.Add(key))
                retention.Add(32);
            return false;
        }

        private static long EntryKey(string id, AttributionEntry entry) => NumericId(id) * 3 + (int)entry;
    }

    private static XElement? Unique(XElement? parent, string name) =>
        parent?.Element(name) is { } element && !element.ElementsAfterSelf(name).Any() ? element : null;

    private static string? Leaf(XElement? parent, string name) =>
        Unique(parent, name) is { HasElements: false } element && element.Value.Trim() is { Length: > 0 } value ? value : null;

    private static bool HasCommonIdentity(XElement root, XElement common, string nature) =>
        Field(common, "NATURE") == nature && Unique(root, "META") == common.Parent &&
        Unique(common.Parent, "META_COMMUN") == common && Leaf(common, "NATURE") == nature &&
        Leaf(common, "ID") is not null && Leaf(common, "ORIGINE") is not null && Leaf(common, "URL") is not null;

    private static AttributionIdentity? ReadIdentity(XElement? spec, string id, PublicationWindow window)
    {
        var chronicle = Unique(spec, "META_TEXTE_CHRONICLE");
        return Leaf(chronicle, "CID") == id && Leaf(chronicle, "NOR") is { } nor &&
            ParsePublication(Leaf(chronicle, "DATE_PUBLI"), window) is { } publication &&
            ParseDate(Leaf(chronicle, "DATE_TEXTE")) is { } signedAt && signedAt <= publication
            ? new AttributionIdentity(id, nor, signedAt, publication) : null;
    }

    private static bool InitialArticleLink(XElement link, string id) =>
        Attribute(link, "id") == id && Attribute(link, "origine") == "JORF" && Attribute(link, "num") == "1" &&
        (string?)link.Attribute("etat") == "" && Attribute(link, "debut") == InitialJorfDate &&
        Attribute(link, "fin") == InitialJorfDate && !link.HasElements && string.IsNullOrWhiteSpace(link.Value);

    private static bool HasInitialArticleVersion(XElement xml, XElement common, string id)
    {
        var article = Unique(Unique(common.Parent, "META_SPEC"), "META_ARTICLE");
        if (Leaf(article, "NUM") != "1" || Leaf(article, "TYPE") != "AUTONOME" ||
            Leaf(article, "DATE_DEBUT") != InitialJorfDate || Leaf(article, "DATE_FIN") != InitialJorfDate)
            return false;

        var originals = Unique(xml, "VERSIONS")?.Elements("VERSION").Elements("LIEN_ART")
            .Where(link => Attribute(link, "origine") != "LEGI" || !IsConsolidatedId(Attribute(link, "id"), "LEGIARTI"))
            .Take(2).ToArray();
        return originals is [var first] && (string?)first.Parent?.Attribute("etat") == "" && InitialArticleLink(first, id);
    }

    private static bool IsConsolidatedId(string? id, string prefix) => id is { Length: 20 } &&
        id.StartsWith(prefix, StringComparison.Ordinal) && id.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', '9') < 0;

    private static string? ReadOffice(string title, DateOnly signedAt, out bool feminine, out string[] appointmentRoles)
    {
        feminine = false;
        appointmentRoles = [];
        var match = AttributionTitle().Match(AttributionText(title));
        if (!match.Success || ParseFrenchDate(match.Groups["date"].Value.ToLowerInvariant()) != signedAt)
            return null;

        feminine = match.Groups["article"].Value.Equals("de la", StringComparison.OrdinalIgnoreCase);
        var role = match.Groups["role"].Value;
        const string attachment = " auprès ";
        if (role.Split(", et auprès ", StringSplitOptions.None) is not [var first, var second])
            return null;

        var gradeEnd = first.IndexOf(attachment, StringComparison.Ordinal);
        if (gradeEnd <= 0)
            return null;

        var secondOffice = first[..(gradeEnd + attachment.Length)] + second;
        if (!first.Equals(secondOffice, StringComparison.OrdinalIgnoreCase) &&
            HasResponsibility(first, feminine, gradeEnd) && HasResponsibility(secondOffice, feminine, gradeEnd))
        {
            appointmentRoles = [first, secondOffice];
            return role;
        }

        return null;
    }

    private static bool HasResponsibility(string office, bool feminine, int gradeEnd) =>
        ReadCabinetPortfolio(office, feminine) is { } portfolio && portfolio.Length > gradeEnd &&
        AttributionResponsibility().IsMatch(portfolio.AsSpan(gradeEnd));

    private static AttributionSignature? ReadAttributionSignature(XElement xml, string path, string id, string role, bool feminine)
    {
        if (Unique(xml, "SIGNATAIRES")?.Elements().Take(2).ToArray() is not [var content] || content.Name != "CONTENU")
            return null;

        var heading = $"{(feminine ? "La" : "Le")} {role},";
        var signers = content.Elements("div").Select((group, index) => (group, index))
            .Where(entry => Field(entry.group, "p") is { } header && AttributionText(header).Equals(heading, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (signers is not [var signer] || signer.group.Elements().Take(3).ToArray() is not [var declaration, var holder] ||
            declaration.Name != "p" || holder.Name != "p" || ArticleLines(signer.group) is not [var signatureRole, var name] ||
            !AttributionText(signatureRole).Equals(heading, StringComparison.OrdinalIgnoreCase) ||
            name.Length > 200 || !CabinetSigner().IsMatch(AttributionText(name)) || CabinetInstitutionalName().IsMatch(name))
            return null;

        return new AttributionSignature(name, $"{signatureRole}\n{name}",
            $"{path} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU/div[{signer.index + 1}] ({id})");
    }

    private static bool MatchesAttributionSubject(string excerpt, AttributionVersion version)
    {
        var line = AttributionText(excerpt);
        var division = line.AsSpan().IndexOfAny('.', ' ');
        if (division > 0 && line.AsSpan(0, division).IndexOfAnyExcept("IVXLCDM") < 0 &&
            (line.AsSpan(division).StartsWith(". - ", StringComparison.Ordinal) ||
                line.AsSpan(division).StartsWith(". – ", StringComparison.Ordinal)))
            line = line[(division + 4)..];

        var subject = $"{(version.Feminine ? "Mme" : "M.")} {AttributionText(version.Signature.Name)}, {version.Role}, ";
        if (!line.StartsWith(subject, StringComparison.OrdinalIgnoreCase))
            return false;

        var continuation = line.AsSpan(subject.Length);
        return !continuation.IsEmpty && char.IsLetter(continuation[0]) &&
            !continuation.StartsWith("et ", StringComparison.OrdinalIgnoreCase) && !OtherCabinetSubject().IsMatch(continuation);
    }

    private static JorfAttributionSourceCitation[] ReadAttributionCitations(
        XElement? details, string path, AttributionIdentity identity, StockRetention retention)
    {
        var citations = new List<JorfAttributionSourceCitation>();
        var position = 0;
        foreach (var link in Unique(details, "LIENS")?.Elements("LIEN") ?? [])
        {
            position++;
            if (Attribute(link, "typelien") != "CITATION" || Attribute(link, "sens") != "source" ||
                Attribute(link, "naturetexte") != "DECRET" || Attribute(link, "cidtexte") is not { } textId ||
                textId == identity.TextId || !TextId().IsMatch(textId) || Attribute(link, "id") != textId ||
                ParseDate(Attribute(link, "datesignatexte")) is not { } date || date > identity.SignedAt)
                continue;

            retention.Add(352 + 2L * path.Length);
            citations.Add(new JorfAttributionSourceCitation(textId, date,
                $"{path} :: /TEXTE_VERSION/META/META_SPEC/META_TEXTE_VERSION/LIENS/LIEN[{position}] ({identity.TextId})"));
        }

        return citations.GroupBy(citation => citation.TextId, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    private static string AttributionText(string value) => CabinetLine(value.Replace('’', '\'').Replace('‐', '-').Replace('‑', '-'))
        .Normalize(NormalizationForm.FormC);

    private readonly record struct AttributionIdentity(string TextId, string Nor, DateOnly SignedAt, DateOnly PublishedAt);
    private sealed record AttributionVersion(AttributionIdentity Identity, string Title, string Role, bool Feminine,
        AttributionSignature Signature, JorfAttributionSourceCitation[] Citations, string[] AppointmentRoles);
    private readonly record struct AttributionStructure(AttributionIdentity Identity, string ArticleId, string Path, int Position);
    private sealed record AttributionArticle(AttributionIdentity Identity, string Title, string Excerpt, string Path);
    private sealed record AttributionSignature(string Name, string Excerpt, string Locator);

    [GeneratedRegex(@"\ADécret(?: n° *[0-9]+-[0-9]+)? du (?<date>" + CalendarDatePattern +
        @") relatif aux attributions (?<article>de la|du) (?<role>[^.;:]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttributionTitle();

    [GeneratedRegex(@"\A chargé[e]? " + CabinetIndependentDomain + @"(?:.*\b" + CabinetIndependentDomainWord + @")?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AttributionResponsibility();
}
