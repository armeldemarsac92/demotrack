using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Demotrack.Ingestion;

internal sealed partial class AssembleeHearingConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "assemblee-hearings";
    internal static readonly Uri CatalogueUrl = new(
        "https://data.assemblee-nationale.fr/static/openData/repository/17/loi/dossiers_legislatifs/Dossiers_Legislatifs.json.zip");
    private const string DocumentDirectory = "json/document/";
    internal const int MaxWindowDays = 31;
    private const int MaxCatalogueBytes = 32 * 1024 * 1024;
    private const int MaxEntryBytes = 1024 * 1024;
    private const int MaxCatalogueEntries = 20_000;
    private const long MaxExpandedDocumentBytes = 64 * 1024 * 1024;
    private const int MaxReportBytes = 12 * 1024 * 1024;
    private const char SymbolBullet = '\uF0BE';
    private const string NamedRole = @"(?<name>\p{Lu}[\p{L}\p{M}’'‐‑-]*(?: (?:d['’]\p{Lu}[\p{L}\p{M}’'‐‑-]*|de|du|des|la|le|van|von|\p{Lu}[\p{L}\p{M}’'‐‑-]*)){1,7})\s*,\s*(?<role>\p{L}[^;.!?]{1,250}\.?)\z";
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly TimeZoneInfo AssemblyTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public async Task<IReadOnlyList<AssembleeHearingReport>> ReadCatalogueAsync(
        DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        (await ReadCatalogueAsync(from, to, byPublication: false, cancellationToken)).Reports;

    public async Task<AssembleeHearingReport?> ReadDepositedReportAsync(
        DateOnly depositedOn, string reportKey, CancellationToken cancellationToken)
    {
        if (!IsReportKey(reportKey))
            throw new ArgumentException("La clé du rapport de l’Assemblée est invalide.", nameof(reportKey));

        var edition = await ReadCatalogueArchiveAsync(depositedOn, depositedOn, byPublication: false,
            cancellationToken, new HashSet<string>(StringComparer.Ordinal) { reportKey });
        return edition.Reports.SingleOrDefault();
    }

    public Task<AssembleeHearingCatalogueRead> ReadPublishedCatalogueAsync(
        DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        ReadCatalogueAsync(from, to, byPublication: true, cancellationToken);

    internal static DateOnly CivilDate(DateTimeOffset timestamp) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timestamp, AssemblyTimeZone).DateTime);

    private async Task<AssembleeHearingCatalogueRead> ReadCatalogueAsync(
        DateOnly from, DateOnly to, bool byPublication, CancellationToken cancellationToken)
    {
        if (to < from || to.DayNumber - from.DayNumber >= MaxWindowDays)
        {
            throw new ArgumentOutOfRangeException(nameof(to), $"La fenêtre du catalogue doit couvrir de 1 à {MaxWindowDays} jours.");
        }

        return await ReadCatalogueArchiveAsync(from, to, byPublication, cancellationToken);
    }

    private async Task<AssembleeHearingCatalogueRead> ReadCatalogueArchiveAsync(
        DateOnly from, DateOnly to, bool byPublication, CancellationToken cancellationToken,
        IReadOnlySet<string>? selectedReports = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var archiveBytes = await DownloadAsync(CatalogueUrl, MaxCatalogueBytes, timeout.Token);
        using var archive = new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxCatalogueEntries)
        {
            throw new InvalidDataException("Le catalogue de l’Assemblée contient trop de fichiers.");
        }

        var entries = archive.Entries.Where(entry => entry.FullName.StartsWith(DocumentDirectory, StringComparison.Ordinal)
            && entry.FullName.EndsWith(".json", StringComparison.Ordinal)
            && !entry.FullName.AsSpan(DocumentDirectory.Length).Contains('/')).ToArray();
        if (entries.Length == 0 || entries.Any(entry => entry.Length is <= 0 or > MaxEntryBytes) ||
            entries.Sum(entry => entry.Length) > MaxExpandedDocumentBytes ||
            entries.DistinctBy(entry => entry.FullName, StringComparer.Ordinal).Count() != entries.Length)
        {
            throw new InvalidDataException("Les documents du catalogue de l’Assemblée sont vides, dupliqués ou hors limites.");
        }

        var reports = new Dictionary<string, AssembleeHearingReport>(StringComparer.Ordinal);
        var invalidPublications = new List<string>();
        var selectedFiles = selectedReports?.Select(key => $"{DocumentDirectory}{key.Split('-', 2)[0]}.json")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (selectedFiles is not null && !selectedFiles.Contains(entry.FullName))
                continue;

            await using var stream = entry.Open();
            var bytes = new byte[checked((int)entry.Length)];
            await stream.ReadExactlyAsync(bytes, timeout.Token);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidDataException("La taille du document diffère de la taille annoncée dans l’archive.");
            }

            using var json = JsonDocument.Parse(bytes);
            var document = Property(json.RootElement, "document");
            var rootKey = String(document, "uid");
            if (rootKey is null || entry.FullName != $"{DocumentDirectory}{rootKey}.json")
            {
                throw new InvalidDataException("Un identifiant de l’Assemblée ne correspond pas à son fichier dans l’archive.");
            }

            CollectReports(document, rootKey, from, to, byPublication, reports, invalidPublications, selectedReports);
        }

        var ordered = byPublication ? reports.Values.OrderBy(report => report.PublishedAt)
            : reports.Values.OrderBy(report => report.DepositDate);
        return new AssembleeHearingCatalogueRead(
            ordered.ThenBy(report => report.Key, StringComparer.Ordinal).ToArray(), invalidPublications);
    }

    public async Task<AssembleeHearingReportRead> ReadReportAsync(
        string reportKey, AssembleeHearingReport observed, CancellationToken cancellationToken)
    {
        if (!IsReportKey(reportKey) || reportKey != observed.Key)
        {
            throw new ArgumentException("La clé du rapport doit correspondre au document du catalogue.", nameof(reportKey));
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var (html, source) = await ReadEditionAsync(observed, timeout.Token);
        using (html)
            return new AssembleeHearingReportRead(observed, source, ReadAffiliations(html, reportKey, timeout.Token));
    }

    internal Task<AssembleeHearingAnalysisInput> ReadForAnalysisAsync(AssembleeHearingReport report,
        string approvedSha256, string anchor, IReadOnlySet<int> approvedParagraphs, CancellationToken token) =>
        ReadForAnalysisAsync(report, approvedSha256, [new(anchor, approvedParagraphs)], token);

    internal async Task<AssembleeHearingAnalysisInput> ReadForAnalysisAsync(AssembleeHearingReport report,
        string approvedSha256, IReadOnlyList<AssembleeHearingSelection> sections, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var (html, source) = await ReadEditionAsync(report, timeout.Token);
        using (html)
        {
            if (source.Sha256 != approvedSha256 || sections.Count == 0)
                return new(report, source, []);

            var approved = new Dictionary<string, AssembleeHearingSelection>(StringComparer.Ordinal);
            foreach (var section in sections)
                if (string.IsNullOrWhiteSpace(section.Anchor) || section.Paragraphs.Count == 0 ||
                    !approved.TryAdd(section.Anchor, section))
                    return new(report, source, []);

            var includesLists = sections.Any(section => section.Lists is { Count: > 0 });
            var includeSectionCoordinates = approved.Count > 1 || includesLists;
            var anchorIds = new HashSet<string>(approved.Keys, StringComparer.Ordinal);
            foreach (var section in sections)
                if (section.Notes is { } notes && notes.Any(note => string.IsNullOrWhiteSpace(note) || !anchorIds.Add(note)))
                    return new(report, source, []);

            if (ResolveUniqueAnchors(html, anchorIds, includeBacklinks: anchorIds.Count > approved.Count, timeout.Token) is not { } anchors)
                return new(report, source, []);

            var capturedSections = new HashSet<string>(StringComparer.Ordinal);
            var paragraphs = new List<AssembleeHearingParagraph>();
            var offset = 0;
            foreach (var appendix in ReadHearingAppendices(html, report.Key, timeout.Token, forTransfer: true))
            {
                if (appendix.Anchor is not { } anchor || !approved.TryGetValue(anchor, out var selection))
                    continue;
                if (!capturedSections.Add(anchor))
                    return new(report, source, []);

                var paragraphOrdinal = 0;
                var listOrdinal = 0;
                var captured = 0;
                var required = selection.Paragraphs.Count + (selection.Lists?.Count ?? 0);
                var capturedNotes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (element, text, locatorInAppendix, informationLocator) in
                    ReadHearingBlocks(appendix, timeout.Token, forTransfer: true))
                {
                    var paragraphLocator = informationLocator ?? locatorInAppendix;
                    int ordinal;
                    string locator;
                    if (paragraphLocator is null)
                    {
                        ordinal = ++listOrdinal;
                        if (selection.Lists?.Contains(ordinal) != true)
                            continue;
                        if (element.LocalName != "li" || text.Length == 0)
                            return new(report, source, []);
                        locator = $"{appendix.Locator} / liste {ordinal}";
                    }
                    else
                    {
                        ordinal = ++paragraphOrdinal;
                        if (!selection.Paragraphs.Contains(ordinal))
                            continue;
                        locator = paragraphLocator;
                    }

                    AssembleeHearingNote[]? notes = null;
                    if (paragraphLocator is not null && selection.Notes is { Count: > 0 } approvedNotes &&
                        !TryReadApprovedNotes(element, approvedNotes, anchors, capturedNotes, timeout.Token, out notes))
                        return new(report, source, []);

                    var number = includesLists ? paragraphs.Count + 1 : offset + ordinal;
                    paragraphs.Add(new(number, locator, text, includeSectionCoordinates ? anchor : null,
                        includeSectionCoordinates ? ordinal : null, IsList: paragraphLocator is null, Notes: notes,
                        IsListEntry: paragraphLocator is null && appendix.TransferListEntries));
                    if (++captured == required)
                        break;
                }

                if (captured != required || capturedNotes.Count != (selection.Notes?.Count ?? 0))
                    return new(report, source, []);
                offset += paragraphOrdinal;
            }

            return new(report, source, capturedSections.Count == approved.Count ? paragraphs.ToArray() : []);
        }
    }

    private static Dictionary<string, IElement?>? ResolveUniqueAnchors(IDocument html, IReadOnlySet<string> approved,
        bool includeBacklinks, CancellationToken token)
    {
        var found = new Dictionary<string, IElement?>(StringComparer.Ordinal);
        foreach (var element in html.QuerySelectorAll("[id], a[name]"))
        {
            token.ThrowIfCancellationRequested();
            var id = element.GetAttribute("id");
            var name = element.LocalName == "a" ? element.GetAttribute("name") : null;
            if (id is not null && (includeBacklinks || approved.Contains(id)) && !found.TryAdd(id, element))
                found[id] = null;
            if (name is not null && name != id && (includeBacklinks || approved.Contains(name)) && !found.TryAdd(name, element))
                found[name] = null;
        }

        return approved.All(anchor => found.TryGetValue(anchor, out var element) && element is not null) ? found : null;
    }

    private static bool TryReadApprovedNotes(IElement paragraph, IReadOnlySet<string> approved,
        IReadOnlyDictionary<string, IElement?> anchors, HashSet<string> captured,
        CancellationToken token, out AssembleeHearingNote[]? notes)
    {
        notes = null;
        var references = paragraph.QuerySelectorAll("a[href^='#']")
            .Select(link => (Anchor: link.GetAttribute("href")![1..], Link: link))
            .Where(item => approved.Contains(item.Anchor)).DistinctBy(item => item.Anchor, StringComparer.Ordinal);
        var attached = new List<AssembleeHearingNote>();
        foreach (var (reference, link) in references)
        {
            token.ThrowIfCancellationRequested();
            if (!captured.Add(reference) || !anchors.TryGetValue(reference, out var target) || target?.Id != reference ||
                ReadNoteText(target, paragraph, anchors) is not { } text)
                return false;

            var marker = Text(link);
            attached.Add(new AssembleeHearingNote(reference, text, marker.Length > 0 ? marker : null));
        }

        if (attached.Count > 0)
            notes = attached.ToArray();
        return true;
    }

    private static string? ReadNoteText(IElement target, IElement paragraph, IReadOnlyDictionary<string, IElement?> anchors)
    {
        if (target is not { LocalName: "div", ChildElementCount: 1, FirstElementChild: { LocalName: "p" } note } ||
            !note.ClassList.Contains("assnatFootnoteText") ||
            target.ChildNodes.Any(node => node is IText && !string.IsNullOrWhiteSpace(node.TextContent)) ||
            note.QuerySelectorAll("*").Any(element =>
                element.LocalName is not ("a" or "span" or "b" or "strong" or "i" or "em" or "sup" or "sub" or "u")) ||
            note.QuerySelectorAll("a[href]") is not [var link] || link.GetAttribute("href") is not { Length: > 1 } href ||
            href[0] != '#' || !anchors.TryGetValue(href[1..], out var backlink) || backlink is null ||
            !paragraph.Contains(backlink))
            return null;

        var text = NoteMarker().Replace(Text(note), "");
        return text.Length == 0 ? null : text;
    }

    private async Task<(IDocument Html, SourceDocument Source)> ReadEditionAsync(AssembleeHearingReport report,
        CancellationToken token)
    {
        var url = report.HtmlUrl;
        var collectedAt = clock.GetUtcNow();
        var bytes = await DownloadAsync(url, MaxReportBytes, token, "text/html");
        if (!HasCompleteHtml(bytes))
            throw new InvalidDataException("Le document HTML de l’Assemblée est incomplet.");

        using var stream = new MemoryStream(bytes);
        var html = await new HtmlParser().ParseDocumentAsync(stream, token);
        try
        {
            ValidateReportCover(html, report);
        }
        catch
        {
            html.Dispose();
            throw;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var source = new SourceDocument($"{Source}:{report.Key}:{hash}", "Assemblée nationale", "Rapports et avis parlementaires",
            report.Key, url.AbsoluteUri, report.Title, collectedAt.ToString("O"), report.PublishedAt?.ToString("O"),
            $"{report.Key}.html", "Licence ouverte Etalab", hash);
        return (html, source);
    }

    internal static bool IsReportKey(string? key) => key is not null && ReportKey().IsMatch(key);

    internal static Uri OfficialReportUrl(string key) => IsReportKey(key)
        ? new Uri($"https://www.assemblee-nationale.fr/dyn/opendata/{key}.html")
        : throw new ArgumentException("La clé du rapport de l’Assemblée est invalide.", nameof(key));

    private static void CollectReports(JsonElement document, string rootKey, DateOnly from, DateOnly to, bool byPublication,
        Dictionary<string, AssembleeHearingReport> reports, List<string> invalidPublications, IReadOnlySet<string>? selectedReports)
    {
        var family = ReadDocumentFamily(document).ToArray();
        var repeatedAnnexes = family.Select(item => AnnexSuffix().Match(String(item.Document, "uid") ?? ""))
            .Where(suffix => suffix.Success)
            .GroupBy(suffix => suffix.Groups["number"].Value.TrimStart('0'), StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var (notice, parent) in family)
        {
            var key = String(notice, "uid");
            var type = String(Property(Property(notice, "classification"), "type"), "code");
            if (key is null || ReportKey().Match(key) is not { Success: true } keyMatch ||
                (selectedReports is not null && !selectedReports.Contains(key)) ||
                (key != rootKey && !key.StartsWith(rootKey + "-", StringComparison.Ordinal)))
                continue;

            var kind = keyMatch.Groups["kind"].Value;
            if (kind == "RINF" ? selectedReports is null || type != kind : type is not null && type != kind)
                continue;

            var divisions = keyMatch.Groups["division"].Captures;
            if (byPublication && divisions.Any(division => !PrintableDivision().IsMatch(division.Value)))
                continue;

            var chrono = Property(Property(notice, "cycleDeVie"), "chrono");
            var title = String(Property(notice, "titres"), "titrePrincipal")?.Trim();
            if (!TryReadDepositDate(String(chrono, "dateDepot"), out var depositedOn) || string.IsNullOrWhiteSpace(title) ||
                (!byPublication && (depositedOn < from || depositedOn > to)))
                continue;

            var publication = String(chrono, "datePublicationWeb");
            var hasPublication = TryReadProviderTimestamp(publication, out var parsedPublication);
            if (publication is not null && !hasPublication)
            {
                if (!byPublication)
                    throw new InvalidDataException($"La date de publication web du rapport {key} est invalide.");
                invalidPublications.Add(key);
            }

            var publishedOn = hasPublication ? CivilDate(parsedPublication) : (DateOnly?)null;
            if (byPublication && !(publishedOn >= from && publishedOn <= to))
                continue;

            var annex = AnnexSuffix().Match(key);
            var uniqueAnnexOfTome = divisions.Count == 2 && divisions[0].Value.StartsWith("t", StringComparison.OrdinalIgnoreCase) &&
                PrintableDivision().IsMatch(divisions[0].Value) && annex.Success && parent == key[..annex.Index] &&
                !repeatedAnnexes.Contains(annex.Groups["number"].Value.TrimStart('0'));
            if (!reports.TryAdd(key, new AssembleeHearingReport(key, title, depositedOn,
                hasPublication ? parsedPublication : null, uniqueAnnexOfTome)))
                throw new InvalidDataException($"La clé du rapport {key} est dupliquée dans le catalogue.");
        }
    }

    private static IEnumerable<(JsonElement Document, string? Parent)> ReadDocumentFamily(JsonElement document, string? parent = null)
    {
        yield return (document, parent);
        var key = String(document, "uid");
        var divisions = Property(Property(document, "divisions"), "division");
        var children = divisions.ValueKind switch
        {
            JsonValueKind.Object => new[] { divisions },
            JsonValueKind.Array => divisions.EnumerateArray().ToArray(),
            _ => []
        };
        foreach (var child in children)
            foreach (var notice in ReadDocumentFamily(child, key))
                yield return notice;
    }

    private static void ValidateReportCover(IDocument html, AssembleeHearingReport report)
    {
        var cover = html.QuerySelectorAll("body > .assnatSection1 p").Take(32)
            .Select(paragraph => NormalizeText(CoverText(paragraph))).ToArray();
        var key = ReportKey().Match(report.Key);
        var number = key.Groups["number"].Value.TrimStart('0');
        var kind = key.Groups["kind"].Value switch
        {
            "AVIS" => "AVIS",
            "RINF" => "RAPPORT D’INFORMATION",
            _ => "RAPPORT"
        };
        if (!cover.Any(line => CoverNumber().Match(line) is { Success: true } match &&
                match.Groups["number"].Value.TrimStart('0') == number) ||
            !cover.Contains("ASSEMBLÉE NATIONALE", StringComparer.OrdinalIgnoreCase) ||
            !cover.Any(line => CoverRegistration().Match(line) is { Success: true } registration &&
                DateOnly.TryParseExact($"{registration.Groups["day"].Value} {registration.Groups["month"].Value} {registration.Groups["year"].Value}",
                    "d MMMM yyyy", French, DateTimeStyles.None, out var date) && date == report.DepositDate) ||
            !cover.Contains(kind, StringComparer.OrdinalIgnoreCase) ||
            !MatchesCoverDivisions(cover, key.Groups["division"].Captures, report) ||
            !html.QuerySelectorAll("body > div[class^='assnatSection']").Where(section => ReportBodySection().IsMatch(section.ClassName ?? ""))
                .Any(section => section.QuerySelectorAll("p").Any(paragraph => Text(paragraph).Any(char.IsLetter))))
        {
            throw new InvalidDataException($"L’export HTML ne contient pas la couverture et le corps du rapport {report.Key}.");
        }
    }

    private static bool MatchesCoverDivisions(string[] cover, CaptureCollection divisions, AssembleeHearingReport report)
    {
        var printed = cover.Select((line, index) => (Division: CoverDivision().Match(line), Index: index))
            .Where(line => line.Division.Success).ToArray();
        var labels = printed.Select(line => $"{line.Division.Groups["kind"].Value[0]}{line.Division.Groups["number"].Value.TrimStart('0')}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expected = divisions.Select(division => $"{division.Value[0]}{division.Value[1..].TrimStart('0')}").ToArray();
        if (labels.SetEquals(expected))
            return true;

        // A standalone budget annex can print only its number and subject, with its tome recorded in the catalogue.
        if (!report.UniqueAnnexOfTome || expected is not [_, var annex] || printed.Length != 1 || !labels.Contains(annex))
            return false;

        var title = report.Title.Split(':', 2, StringSplitOptions.TrimEntries);
        var headings = cover.Skip(printed[0].Index + 1).Where(line => line.Length > 0).ToArray();
        if (title.Length == 2 && headings.Length > 1 && CoverRapporteur().IsMatch(headings[1]) &&
            string.Equals(headings[0], NormalizeText(report.Title), StringComparison.OrdinalIgnoreCase))
            return true;

        var subjects = report.Title.Split(';', StringSplitOptions.TrimEntries);
        if (title.Length == 1 && subjects.Length > 1 && subjects.All(subject => subject.Length > 0) &&
            headings.Length > subjects.Length && CoverRapporteur().IsMatch(headings[subjects.Length]) &&
            headings.Take(subjects.Length)
                .Select(line => line.Replace('’', '\''))
                .SequenceEqual(subjects.Select(subject => NormalizeText(subject).Replace('’', '\'')),
                    StringComparer.OrdinalIgnoreCase))
            return true;

        if (title[0].Length == 0 || headings.Length < title.Length || !string.Equals(headings[0].TrimEnd(' ', ':'), NormalizeText(title[0]),
            StringComparison.OrdinalIgnoreCase))
            return false;

        return title.Length == 1 || string.Equals(headings[1], NormalizeText(title[1].Split(';', 2)[0]),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string CoverText(INode node, string lineBreak = " ") => node switch
    {
        IElement { LocalName: "br" } => lineBreak,
        IElement element => string.Concat(element.ChildNodes.Select(child => CoverText(child, lineBreak))),
        IText text => text.TextContent,
        _ => ""
    };

    private static IReadOnlyList<AssembleeHearingAffiliation> ReadAffiliations(
        IDocument html, string reportKey, CancellationToken cancellationToken)
    {
        var affiliations = new List<AssembleeHearingAffiliation>();
        var informationAffiliations = new List<AssembleeHearingAffiliation>();
        foreach (var appendix in ReadHearingAppendices(html, reportKey, cancellationToken))
        {
            string? organization = null;
            string? informationOrganization = null;
            foreach (var (element, text, locator, informationLocator) in ReadHearingBlocks(appendix, cancellationToken))
            {
                if (informationLocator is not null &&
                    ReadInformationAffiliation(element, text, informationLocator, ref informationOrganization) is { } affiliation)
                    informationAffiliations.Add(affiliation);

                if (locator is null)
                {
                    if (informationLocator is not null)
                        continue;

                    organization = text.Length > 0 && !HearingDate().IsMatch(text)
                        ? ReadOrganizationLabel(element, text) : null;
                    continue;
                }

                if (element.QuerySelector("a[href], br") is not null ||
                    ((appendix.SymbolLayout || appendix.BudgetLayout) && HearingDate().IsMatch(text)))
                {
                    organization = null;
                    continue;
                }

                var personText = appendix.SymbolLayout ? ReadSymbolPersonText(element, text) : text;
                var dashedLayout = appendix.BudgetLayout ||
                    (appendix.NumberedLayout && element.ClassList.Contains("assnatANTexte"));
                var dashed = dashedLayout && text.StartsWith("– ", StringComparison.Ordinal);
                if (dashed)
                    personText = text[2..].TrimEnd(' ', ';');

                var person = appendix.BudgetLayout
                    ? (dashed ? BudgetPersonLine().Match(personText) : Match.Empty) : PersonLine().Match(personText);
                if (!person.Success)
                {
                    organization = dashed ? null : ReadOrganizationLabel(element, dashedLayout ? text.TrimEnd(' ', ':') : text);
                    continue;
                }

                var role = person.Groups["role"].Value;
                if (reportKey.StartsWith("RINF", StringComparison.Ordinal) && IsGroupLabel(organization))
                {
                    if (ReadExplicitGroupRole(organization, role) is not { } explicitRole)
                        continue;
                    role = explicitRole;
                }
                else if (appendix.BudgetLayout && BudgetGroupSuffix().Match(role) is { Success: true } group)
                {
                    var namedGroup = group.Groups["organization"].Value;
                    if (!string.Equals(namedGroup, organization, StringComparison.Ordinal) &&
                        !(organization?.StartsWith(GroupPrefix, StringComparison.OrdinalIgnoreCase) == true &&
                            string.Equals(namedGroup, organization[GroupPrefix.Length..], StringComparison.Ordinal)))
                        continue;
                    role = role[..group.Index];
                }

                if (organization is not null && (!appendix.BudgetLayout || BudgetHearingRole().IsMatch(role)) &&
                    !AmbiguousRole().IsMatch(role) && !NamedRoleAffiliation().IsMatch(role) &&
                    (!(appendix.SymbolLayout || dashedLayout) || !CapitalizedRoleEnding().IsMatch(role)))
                {
                    affiliations.Add(new AssembleeHearingAffiliation(organization, person.Groups["name"].Value, role, locator, text));
                }
            }
        }

        affiliations.AddRange(informationAffiliations);
        return affiliations;
    }

    private readonly record struct HearingAppendix(IElement Heading, string? Anchor, string? Locator, bool SymbolLayout,
        bool BudgetLayout, bool NumberedLayout, bool TransferListEntries, string? InformationLocator);

    private static IEnumerable<HearingAppendix> ReadHearingAppendices(
        IDocument html, string reportKey, CancellationToken cancellationToken, bool forTransfer = false)
    {
        var sectionNumber = 0;
        var informationReport = reportKey.StartsWith("RINF", StringComparison.Ordinal);
        List<(HearingAppendix Appendix, bool TransferLayout, bool ExtendedTitle)> transferAppendices = [];
        foreach (var heading in html.QuerySelectorAll("h1, h2, h3, h4, h5, h6, p"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var title = Text(heading);
            var symbolLayout = SymbolAppendixLabel().IsMatch(title);
            var appendix = AppendixLabel().Match(title);
            var budgetLayout = BudgetAppendixLabel().IsMatch(title);
            var anchoredLayout = symbolLayout || budgetLayout;
            var inBodySection = heading.ParentElement is { LocalName: "div", ParentElement.LocalName: "body" } bodySection &&
                ReportBodySection().IsMatch(bodySection.ClassName ?? "");
            var informationAnchor = informationReport && inBodySection && heading.LocalName == "p" &&
                IsSectionHeading(heading) && BudgetAppendixLabel().IsMatch(NormalizeText(CoverText(heading))) &&
                heading.QuerySelectorAll("a[id]").Where(anchor => !string.IsNullOrWhiteSpace(anchor.TextContent))
                    .ToArray() is [{ Id.Length: > 0 } informationHeadingAnchor] ? informationHeadingAnchor.Id : null;
            var originalLabel = anchoredLayout || appendix.Success || informationAnchor is not null;
            var transferTitle = !originalLabel && forTransfer && inBodySection
                ? (heading.QuerySelector("br") is null ? title : NormalizeText(CoverText(heading))) : null;
            var mixedLabel = transferTitle is not null && MixedHearingTitle().IsMatch(transferTitle);
            var transferLabel = transferTitle is null ? Match.Empty : TransferAppendixLabel().Match(transferTitle);
            if (transferTitle is not null && transferTitle != title && !transferLabel.Success)
                transferLabel = TransferAppendixLabel().Match(title);
            var newLabel = mixedLabel || transferLabel.Success;
            if (!originalLabel && !newLabel)
                continue;

            var linkedHeading = heading.QuerySelector("a[href]") is not null;
            if (forTransfer && linkedHeading)
                continue;

            var anchor = heading.Id;
            var start = heading;
            if (mixedLabel)
            {
                if (string.IsNullOrWhiteSpace(anchor))
                {
                    if (heading.QuerySelectorAll("a[id], a[name]")
                        .Where(a => MixedHearingBoundary().IsMatch(NormalizeText(CoverText(a)))).ToArray() is not [var titleAnchor])
                        continue;
                    anchor = titleAnchor.GetAttribute("id") ?? titleAnchor.GetAttribute("name");
                }

                if (string.IsNullOrWhiteSpace(anchor) || ReadMixedHearingStart(heading, cancellationToken) is not { } oralStart)
                    continue;
                start = oralStart;
            }
            if (string.IsNullOrWhiteSpace(anchor))
            {
                var namedAnchor = heading.QuerySelectorAll("a[id], a[name]")
                    .OrderByDescending(element => !string.IsNullOrWhiteSpace(element.TextContent)).FirstOrDefault();
                anchor = namedAnchor?.GetAttribute("id") ?? namedAnchor?.GetAttribute("name");
            }
            var anchoredBody = !string.IsNullOrWhiteSpace(anchor) && inBodySection;
            var standardLayout = (anchoredLayout ? anchoredBody : appendix.Success) && !linkedHeading &&
                (IsSectionHeading(heading) || IsBold(heading));
            var newLayout = newLabel && anchoredBody && (IsSectionHeading(heading, ignoreInlineBookmarks: true) ||
                heading.HasAttribute("id") || IsBold(heading));
            if (!standardLayout && informationAnchor is null && !newLayout)
                continue;

            if (standardLayout)
                sectionNumber++;

            var locator = !standardLayout ? null : string.IsNullOrWhiteSpace(anchor)
                ? $"{reportKey} / annexe {sectionNumber}" : $"{reportKey}#{anchor} / annexe {sectionNumber}";
            var informationLocator = informationAnchor is null || (forTransfer && standardLayout && anchor != informationAnchor)
                ? null : $"{reportKey}#{informationAnchor} / annexe";
            var section = new HearingAppendix(start, standardLayout || newLayout ? anchor : informationAnchor, locator,
                symbolLayout, budgetLayout, anchoredBody && appendix.Groups["number"].Success,
                anchoredBody && !symbolLayout && (standardLayout || newLayout), informationLocator);
            if (forTransfer)
                transferAppendices.Add((section, newLayout, mixedLabel || transferLabel.Groups["meetings"].Success));
            else
                yield return section;
        }

        // Keep the existing standard and transfer ordinals, even when an extended title comes first.
        var extensionNumber = sectionNumber + transferAppendices.Count(section => section.TransferLayout && !section.ExtendedTitle);
        foreach (var (section, transferLayout, extendedTitle) in transferAppendices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return transferLayout
                ? section with { Locator = $"{reportKey}#{section.Anchor} / annexe {(extendedTitle ? ++extensionNumber : ++sectionNumber)}" }
                : section;
        }
    }

    private static IElement? ReadMixedHearingStart(IElement heading, CancellationToken token)
    {
        var first = heading.NextElementSibling;
        while (first is { LocalName: "p" } && !first.HasAttribute("id") && !IsSectionHeading(first) &&
            TransferPrelude().IsMatch(Text(first)))
        {
            token.ThrowIfCancellationRequested();
            first = first.NextElementSibling;
        }

        var start = first is { LocalName: "p" } oralHeading && !oralHeading.HasAttribute("id") &&
            oralHeading.QuerySelector("[id], a[name], a[href]") is null &&
            OralOnlyHeading().IsMatch(Text(oralHeading)) ? oralHeading : heading;
        for (var block = start.NextElementSibling; block is { LocalName: "p" }; block = block.NextElementSibling)
        {
            token.ThrowIfCancellationRequested();
            var text = Text(block);
            if (WrittenContributionsHeading().IsMatch(text) || block.QuerySelector("br") is not null &&
                WrittenContributionsHeading().IsMatch(NormalizeText(CoverText(block))))
                return start;
            if (block.HasAttribute("id") || IsSectionHeading(block, ignoreInlineBookmarks: true) || IsTransferBoundary(block, text))
                break;
        }
        return null;
    }

    private static IEnumerable<(IElement Element, string Text, string? Locator, string? InformationLocator)> ReadHearingBlocks(
        HearingAppendix appendix, CancellationToken cancellationToken, bool forTransfer = false)
    {
        var paragraphNumber = 0;
        var anchoredLayout = appendix.SymbolLayout || appendix.BudgetLayout;
        var numberedTransfer = forTransfer && appendix.NumberedLayout;
        var standard = appendix.Locator is not null;
        var information = appendix.InformationLocator is not null;
        for (var block = appendix.Heading.NextElementSibling; block is not null; block = block.NextElementSibling)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (standard && appendix.SymbolLayout && block.LocalName == "ul")
            {
                information = false;
                if (forTransfer && block.QuerySelectorAll("li, p").Any(item => IsTransferBoundary(item, Text(item))))
                    yield break;

                var item = block.ChildElementCount == 1 ? block.FirstElementChild : null;
                if (item is { LocalName: "li" } && item.QuerySelector("ul, ol, p, a[id], a[name], a[href], br") is null)
                {
                    var label = Text(item);
                    if (SectionBoundaryLabel().IsMatch(label))
                        yield break;
                    yield return (item, label, null, null);
                }
                else
                {
                    yield return (block, "", null, null);
                }
                continue;
            }

            if (standard && forTransfer && appendix.TransferListEntries && block.LocalName == "ul")
            {
                if (block.HasAttribute("id") || SectionStyle().IsMatch(block.ClassName ?? "") ||
                    block.ChildElementCount == 0 ||
                    block.ChildNodes.Any(node => node is IText && !string.IsNullOrWhiteSpace(node.TextContent)) ||
                    block.Children.Any(item => !IsSimpleListEntry(item)))
                    yield break;

                foreach (var item in block.Children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var label = Text(item);
                    if (IsTransferBoundary(label))
                        yield break;
                    yield return (item, label, null, null);
                }
                continue;
            }

            if (standard && numberedTransfer && block.LocalName == "br" && !block.HasAttribute("id") &&
                ColumnBreak().IsMatch(block.GetAttribute("style") ?? ""))
                continue;

            if (block.LocalName != "p")
                yield break;

            var text = Text(block);
            if (forTransfer && IsTransferBoundary(block, text))
                yield break;

            var sectionBoundary = SectionBoundaryLabel().IsMatch(text);
            standard = standard && !((anchoredLayout || forTransfer) && !string.IsNullOrWhiteSpace(block.Id)) &&
                !IsSectionHeading(block,
                    ignoreBulletBookmarks: appendix.BudgetLayout && text.StartsWith("– ", StringComparison.Ordinal),
                    ignoreInlineBookmarks: forTransfer) &&
                !(sectionBoundary && (anchoredLayout || IsBold(block)));
            information = information && !(forTransfer && block.HasAttribute("id")) &&
                !sectionBoundary && !IsSectionHeading(block, ignoreInlineBookmarks: forTransfer) &&
                block.QuerySelector("a[href], br") is null;
            if (!standard && !information)
                yield break;

            paragraphNumber++;
            yield return (block, text, standard ? $"{appendix.Locator} / paragraphe {paragraphNumber}" : null,
                information ? $"{appendix.InformationLocator} / paragraphe {paragraphNumber}" : null);
        }
    }

    private static bool IsTransferBoundary(IElement element, string text)
    {
        if (IsTransferBoundary(text))
            return true;
        if (element.QuerySelector("br") is null)
            return false;

        const char lineBreak = '\u2028';
        var lines = CoverText(element, lineBreak.ToString());
        return IsTransferBoundary(NormalizeText(lines)) ||
            NumberedChapterHeading().IsMatch(NormalizeText(lines.Split(lineBreak, 2)[0]));
    }

    private static bool IsTransferBoundary(string title)
    {
        var label = title.TrimStart(' ', '•', '▪', '-', '–', '—', '\uF0B7', '\uF0D8', SymbolBullet);
        return SectionBoundaryLabel().IsMatch(label) || AppendixLabel().IsMatch(label) ||
            SymbolAppendixLabel().IsMatch(label) || BudgetAppendixLabel().IsMatch(label) ||
            TransferAppendixLabel().IsMatch(label) || MixedHearingBoundary().IsMatch(label) ||
            WrittenContributionsHeading().IsMatch(label) || QuestionnaireHeading().IsMatch(label) ||
            TravelHeading().IsMatch(label) || NumberedChapterHeading().IsMatch(label);
    }

    private static bool IsSimpleListEntry(IElement item) =>
        item.LocalName == "li" && !item.HasAttribute("id") && !SectionStyle().IsMatch(item.ClassName ?? "") &&
        item.QuerySelector("[id], a[name], a[href]") is null &&
        item.QuerySelectorAll("*").All(element =>
            element.LocalName is ("a" or "span" or "b" or "strong" or "i" or "em" or "sup" or "sub" or "u"));

    private static string? ReadOrganizationLabel(IElement element, string text)
    {
        var label = text.TrimEnd(' ', '*');
        return OrganizationLabel().IsMatch(label) && !GroupLabel().IsMatch(label) &&
            !CompositeLabel().IsMatch(label) && IsBold(element) ? label : null;
    }

    private static string ReadSymbolPersonText(IElement block, string text)
    {
        if (!text.StartsWith(SymbolBullet))
        {
            return "";
        }

        var marker = block;
        while (marker.ChildNodes.FirstOrDefault(node => !string.IsNullOrWhiteSpace(node.TextContent)) is IElement child)
        {
            marker = child;
        }

        return marker.LocalName == "span" && Text(marker) == SymbolBullet.ToString() &&
            SymbolFont().IsMatch(marker.GetAttribute("style") ?? "") ? text[1..].TrimStart() : "";
    }

    private static bool IsSectionHeading(IElement element, bool ignoreBulletBookmarks = false, bool ignoreInlineBookmarks = false) =>
        element.LocalName != "p" || SectionStyle().IsMatch(element.ClassName ?? "") ||
        element.QuerySelectorAll("a[id]:not([href]), a[name]:not([href])")
            .Any(anchor => !(ignoreBulletBookmarks && Text(anchor) is ("" or "–")) &&
                !(ignoreInlineBookmarks && anchor.Id is { } id && WordBookmark().IsMatch(id) && !anchor.HasAttribute("name")));

    private static bool IsBold(IElement element)
    {
        if (element.LocalName is "b" or "strong" || BoldStyle().IsMatch(element.GetAttribute("style") ?? ""))
        {
            return true;
        }

        var childrenWithText = element.ChildNodes.Where(node => !string.IsNullOrWhiteSpace(node.TextContent));
        return childrenWithText.All(node => node is IElement child && IsBold(child));
    }

    private async Task<byte[]> DownloadAsync(Uri url, int byteLimit, CancellationToken cancellationToken,
        string? expectedMediaType = null, HttpContent? form = null)
    {
        using var client = clients.CreateClient(Source);
        using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, url) { Content = form };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.RequestMessage?.RequestUri is not { IsAbsoluteUri: true } responseUri || responseUri.AbsoluteUri != url.AbsoluteUri)
        {
            throw new InvalidDataException("L’Assemblée nationale n’a pas répondu directement à l’URL officielle.");
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidDataException("L’Assemblée nationale n’a pas renvoyé un document complet.");
        }
        if (expectedMediaType is not null &&
            !expectedMediaType.Equals(response.Content.Headers.ContentType?.MediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Le document de l’Assemblée n’est pas publié au format HTML.");
        }

        await response.Content.LoadIntoBufferAsync(byteLimit, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private static bool HasCompleteHtml(byte[] bytes) =>
        ReportEnding().IsMatch(Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, bytes.Length - 256))));

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool TryReadDepositDate(string? value, out DateOnly date)
    {
        if (TryReadProviderTimestamp(value, out var timestamp))
        {
            date = DateOnly.FromDateTime(timestamp.DateTime);
            return true;
        }
        return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool TryReadProviderTimestamp(string? value, out DateTimeOffset date) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static string Text(IElement element) => NormalizeText(element.TextContent);

    private static string NormalizeText(string value) =>
        Whitespace().Replace(value, " ").Trim().Normalize(NormalizationForm.FormC);

    [GeneratedRegex(@"\A\(\[\d+\]\)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex NoteMarker();

    [GeneratedRegex(@"\A(?<kind>AVIS|RAPP|RINF)ANR5L17B(?<number>[0-9]{4,6})(?:-(?<division>[a-zA-Z0-9]{1,16})){0,3}\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ReportKey();

    [GeneratedRegex(@"</body>\s*</html>\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReportEnding();

    [GeneratedRegex(@"\AN°\s*(?<number>[0-9]{1,6})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverNumber();

    [GeneratedRegex(@"\A(?<kind>tome|volume|annexe) (?:n°\s*)?(?<number>[0-9]{1,6}|[IVXLCDM]+)(?: *[:–—-] .+)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverDivision();

    [GeneratedRegex(@"\A[tva](?:[0-9]{1,6}|[IVXLCDM]+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrintableDivision();

    [GeneratedRegex(@"-a(?<number>[0-9]{1,6})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnnexSuffix();

    [GeneratedRegex(@"\AEnregistré à la Présidence de l[’']Assemblée nationale le (?:(?<day>1)er|(?<day>[0-9]{1,2})) ?(?<month>\p{L}+) (?<year>[0-9]{4})\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverRegistration();

    [GeneratedRegex(@"\A(?:rapporteur spécial|rapporteure spéciale) *: *\S", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoverRapporteur();

    [GeneratedRegex(@"\AassnatSection(?:[2-9]|[1-9][0-9]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReportBodySection();

    [GeneratedRegex(@"\A(?:(?:annexe(?: (?:n° *)?(?<number>[0-9IVXLCDM]+))? *[:–—-]) *)?liste des (?:personnes|personnalités) (?:entendues|auditionnées)(?: par (?:le rapporteur|la rapporteure|les rapporteur(?:e)?s|la commission))? *:?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppendixLabel();

    [GeneratedRegex(@"\Apersonnes entendues par (?:les rapporteurs|la commission spéciale) *:?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SymbolAppendixLabel();

    [GeneratedRegex(@"\A(?:annexe *[:–—-] *)?liste des (?:personnes|personnalités) (?:entendues|auditionnées) *par (?:le rapporteur spécial|la rapporteure spéciale|les rapporteur(?:e)?s spécia(?:ux|les)) *:?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BudgetAppendixLabel();

    private const string TransferTitlePrefix = @"\A(?:annexe(?: (?:n[°º.]? *)?(?:[0-9]+|[IVXLCDM]+))?(?: *[:–—-] *| +))?(?:liste des )?";
    private const string HearingAuthority = @"(?: par (?:le rapporteur(?: spécial)?|la rapporteure(?: spéciale)?|les (?:rapporteurs(?: spéciaux)?|rapporteures(?: spéciales)?)|la commission(?: spéciale)?)(?: pour avis)?)?";
    private const string MixedHearingPrefix = TransferTitlePrefix +
        @"(?:auditions|(?:personnes|personnalités) (?:entendues|auditionnées)) et (?:des )?contributions? (?:écrites?(?: reçues?)?|reçues?)\b";

    [GeneratedRegex(TransferTitlePrefix + @"(?:personnes|personnalités) (?:entendues|auditionnées(?<meetings> ou rencontrées)?)" + HearingAuthority + @" *:?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransferAppendixLabel();

    [GeneratedRegex(MixedHearingPrefix + HearingAuthority + @" *:?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MixedHearingTitle();

    [GeneratedRegex(MixedHearingPrefix,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MixedHearingBoundary();

    [GeneratedRegex(@"\Aréponses? (?:à (?:un|des)|au|aux) questionnaires?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuestionnaireHeading();

    [GeneratedRegex(@"\A(?:\(par ordre chronologique\))?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransferPrelude();

    [GeneratedRegex(@"\A(?:auditions|liste des personnes (?:entendues|auditionnées)) *:?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OralOnlyHeading();

    [GeneratedRegex(@"\A(?:liste des )?contributions? écrites?(?: reçues?)? *:?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WrittenContributionsHeading();

    [GeneratedRegex(@"\Adéplacements? *:?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TravelHeading();

    [GeneratedRegex(@"\Achapitre (?:[0-9]+|[IVXLCDM]+)(?:er)?(?: *[:.–—-].*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedChapterHeading();

    [GeneratedRegex(@"(?:\A|\s)assnatAN(?:[1-9]PARTIE|Titre[1-9])(?:\s|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SectionStyle();

    [GeneratedRegex(@"\A_Hlk[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex WordBookmark();

    [GeneratedRegex(@"(?:\A|;)\s*mso-column-break-before\s*:\s*always\s*(?:;|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ColumnBreak();

    [GeneratedRegex(@"(?:\A|;)\s*font-weight\s*:\s*(?:bold|[6-9]00)\s*(?:;|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BoldStyle();

    [GeneratedRegex(@"(?:\A|;)\s*font-family\s*:\s*Symbol\s*(?:;|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SymbolFont();

    [GeneratedRegex(@"\A(?:lundi|mardi|mercredi|jeudi|vendredi|samedi|dimanche) [0-9]{1,2}(?:er)? \p{L}+ [0-9]{4}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HearingDate();

    [GeneratedRegex(@"\A(?:M\.|Mme) " + NamedRole, RegexOptions.CultureInvariant)]
    private static partial Regex PersonLine();

    [GeneratedRegex(@"\A(?>(?:M\. |Mme |Monsieur |Madame )?)" + NamedRole, RegexOptions.CultureInvariant)]
    private static partial Regex BudgetPersonLine();

    [GeneratedRegex(@"\A(?:(?:sous[‐‑-])?direct(?:eur|rice)|chef(?:fe)?|secrétaire|président(?:e)?|responsable|délégué(?:e)?|chargé(?:e)?|adjoint(?:e)?|conseill(?:er|ère)|administrat(?:eur|rice))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BudgetHearingRole();

    [GeneratedRegex(@" (?i:du groupe) (?<organization>[\p{Lu}\p{N}][^.]*)\.?\z", RegexOptions.CultureInvariant)]
    private static partial Regex BudgetGroupSuffix();

    [GeneratedRegex(@"\b(?:chez|ancien(?:ne)?|exerçait)\b|\bM\. |\bMme |\A(?:a déclaré|a indiqué|s['’]est exprimé)\b|\bet (?:directeur|directrice|président|présidente|responsable|délégué|déléguée|chef|cheffe|membre)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AmbiguousRole();

    [GeneratedRegex(@"\b(?i:d['’]|(?:de|du|des|pour|à|au|aux|of|at) (?:la |le |les |l['’])?)[«“""]?\p{Lu}",
        RegexOptions.CultureInvariant)]
    private static partial Regex NamedRoleAffiliation();

    // A bare capitalized suffix can identify the person's employer within an umbrella organization's delegation.
    [GeneratedRegex(@" \p{Lu}[\p{L}\p{M}’'‐‑-]*(?: \p{Lu}[\p{L}\p{M}’'‐‑-]*)*\.?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CapitalizedRoleEnding();

    [GeneratedRegex(@"\A[\p{Lu}\p{N}][^:;.!?–—/]{0,179}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationLabel();

    [GeneratedRegex(@"\A(?:auditions?|tables?[ \-‐‑–—]rondes?|participants?|personnalités?|personnes?|experts?|expertes?|universitaires?|contributions?|annexes?|par ordre|synthèse|remerciements|sources|travaux|Mme)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroupLabel();

    [GeneratedRegex(@" [\+&] | (?i:et) \p{Lu}", RegexOptions.CultureInvariant)]
    private static partial Regex CompositeLabel();

    [GeneratedRegex(@"\A(?:annexes?\b|contributions? (?:écrites?|reçues?)\b|bibliographie\b|table des matières\b|liste des (?:contributions|déplacements|documents)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SectionBoundaryLabel();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}

internal sealed record AssembleeHearingReport(string Key, string Title, DateOnly DepositDate, DateTimeOffset? PublishedAt,
    bool UniqueAnnexOfTome = false)
{
    public Uri HtmlUrl => AssembleeHearingConnector.OfficialReportUrl(Key);
}

internal sealed record AssembleeHearingCatalogueRead(IReadOnlyList<AssembleeHearingReport> Reports,
    IReadOnlyList<string> InvalidPublications);

internal sealed record AssembleeHearingReportRead(AssembleeHearingReport Report, SourceDocument Document,
    IReadOnlyList<AssembleeHearingAffiliation> Affiliations);

internal sealed record AssembleeHearingAffiliation(string Organization, string RawName, string Role, string Locator, string Excerpt,
    DateOnly? EffectiveFrom = null, DateOnly? EffectiveTo = null);


internal sealed record AssembleeHearingAnalysisInput(AssembleeHearingReport Report, SourceDocument Document,
    AssembleeHearingParagraph[] Paragraphs);

internal sealed record AssembleeHearingSelection(string Anchor, IReadOnlySet<int> Paragraphs,
    IReadOnlySet<int>? Lists = null, IReadOnlySet<string>? Notes = null);

internal sealed record AssembleeHearingParagraph(int Number, string Locator, string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SectionAnchor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? NumberInSection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsList = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AssembleeHearingNote[]? Notes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsListEntry = false);

internal sealed record AssembleeHearingNote(string Anchor, string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Marker = null);
