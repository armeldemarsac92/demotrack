using AngleSharp.Dom;

namespace Demotrack.Canonical;

internal sealed partial class SenatHearingObservations
{
    internal async Task<SenateHearingEdition> ReadCommissionMinutesAsync(Uri url, CancellationToken token)
    {
        if (!TryReadOfficialLink(Origin, url.AbsoluteUri, out _) || url.Fragment.Length != 0 ||
            !TryReadMinutesPath(url.AbsolutePath, out var week))
            throw new InvalidDataException("Le chemin du compte rendu du Sénat est invalide.");
        using var timeout = ReadTimeout(token);
        using var client = clients.CreateClient(Source);
        var bytes = await DownloadAsync(client, url, timeout.Token);
        using var html = await ParseAsync(bytes, timeout.Token);
        var knownBy = CurrentSearchDate();
        if (html.QuerySelectorAll("header h1.page-title") is not [var title] ||
            !Text(title).StartsWith("COMPTES RENDUS ", StringComparison.OrdinalIgnoreCase) ||
            html.QuerySelectorAll(".page-content > .container") is not [var content] ||
            content.QuerySelectorAll(":scope > ul.list-links") is not [var contents])
            throw new InvalidDataException("Le sommaire officiel du compte rendu du Sénat est introuvable.");

        var links = contents.QuerySelectorAll("li > a[href]").ToLookup(link => link.GetAttribute("href"), StringComparer.Ordinal);
        List<HearingPassage> passages = [];
        DateOnly? date = null;
        string? dateAnchor = null;
        string? session = null;
        foreach (var block in content.QuerySelectorAll("h1, h2, h3, h4, h5, h6, p"))
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (block.ParentElement != content && !(block.ParentElement?.ClassList.Contains("sh_indent") == true &&
                block.ParentElement.ParentElement == content))
                continue;
            var anchor = block.Id is { Length: > 0 } ? block.Id : block.PreviousElementSibling is { LocalName: "a" } marker &&
                !marker.HasAttribute("href") && Text(marker).Length == 0 ? marker.GetAttribute("name") : null;
            if (block.LocalName == "h2")
            {
                session = null;
                date = SenateHearingAnalysisEnrichment.ParseHearingDate(Text(block), knownBy);
                dateAnchor = date is { } day && day.DayNumber - week.DayNumber is >= 0 and < 7 &&
                    HasContentsAnchor(anchor, block) ? anchor : null;
                if (dateAnchor is not null)
                    passages.Add(new HearingPassage(dateAnchor, Text(block)));
            }
            else if (block.LocalName == "h3")
            {
                session = dateAnchor is not null && HasContentsAnchor(anchor, block) &&
                    Text(block).Contains("Audition", StringComparison.OrdinalIgnoreCase) ? anchor : null;
            }
            else if (block.LocalName != "p")
                session = null;
            else if (date is { } on && dateAnchor is not null && session is not null &&
                anchor is { } paragraph && System.Text.RegularExpressions.Regex.IsMatch(paragraph, @"\Apar[0-9]{1,6}\z") &&
                block.ChildNodes.FirstOrDefault(node => node is IElement || node is IText && !string.IsNullOrWhiteSpace(node.TextContent))
                    is IElement { LocalName: "strong" } speaker && Text(speaker).Length != 0)
            {
                passages.Add(new HearingPassage(paragraph, Text(speaker), new HearingReference(on, dateAnchor, session, paragraph)));
            }
        }
        if (passages.Select(p => p.Locator).Distinct(StringComparer.Ordinal).Count() != passages.Count)
            throw new InvalidDataException("Les repères du compte rendu du Sénat ne sont pas uniques.");
        var scope = url.AbsolutePath;
        var document = SenateDocument(scope, (Text(title), week), Text(title), url, bytes, "minutes");
        return new(scope, new HearingAsset(document, null, url.AbsoluteUri, passages.ToArray(), bytes));

        bool HasContentsAnchor(string? anchor, IElement block) => anchor is not null &&
            links["#" + anchor].ToArray() is [var link] && Text(link) == Text(block);
    }
}
