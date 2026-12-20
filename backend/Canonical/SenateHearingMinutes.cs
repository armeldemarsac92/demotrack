using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Demotrack.Canonical.Ingestion;

namespace Demotrack.Canonical;

internal static class SenateHearingMinutes
{
    private const string MinutesLink = @"\A(?<edition>https://www\.senat\.fr/compte-rendu-commissions/" +
        @"(?<week>[0-9]{8})/[a-z0-9][a-z0-9_-]{0,99}\.html)#(?<paragraph>par[0-9]{1,6})\z";
    private const string ContentsAnchor = @"\Atoc[0-9]{1,6}\z";

    internal static bool Matches(HearingReference reference, byte[] html, string sha256, string url,
        string[] passages, string holder, DateOnly knownBy)
    {
        var (on, dateAnchor, sessionAnchor, paragraphAnchor) = reference;
        if (html is not { Length: > 0 } || string.IsNullOrWhiteSpace(holder) || url is null || dateAnchor is null || sessionAnchor is null ||
            passages is not [var datePassage, var speakerPassage] ||
            !Regex.IsMatch(dateAnchor, ContentsAnchor) || !Regex.IsMatch(sessionAnchor, ContentsAnchor) ||
            Regex.Match(url, MinutesLink) is not { Success: true } link ||
            link.Groups["paragraph"].Value != paragraphAnchor ||
            !DateOnly.TryParseExact(link.Groups["week"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var week) ||
            week.DayOfWeek != DayOfWeek.Monday || on.DayNumber - week.DayNumber is < 0 or >= 7 ||
            Convert.ToHexStringLower(SHA256.HashData(html)) != sha256 ||
            !Regex.IsMatch(Encoding.UTF8.GetString(html.AsSpan(Math.Max(0, html.Length - 256))), @"</body>\s*</html>\s*\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return false;

        using var stream = new MemoryStream(html);
        using var page = new HtmlParser().ParseDocument(stream);
        var canonical = page.QuerySelectorAll("head link[rel='canonical']");
        if (canonical.Length > 0 && (canonical is not [var official] || official.GetAttribute("href") != link.Groups["edition"].Value) ||
            page.QuerySelectorAll("head title") is not [var title] || Text(title).Length == 0 ||
            page.QuerySelectorAll("header h1.page-title") is not [var heading] ||
            !Text(heading).StartsWith("COMPTES RENDUS ", StringComparison.OrdinalIgnoreCase) ||
            page.QuerySelectorAll(".page-content > .container") is not [var content] ||
            content.QuerySelectorAll(":scope > ul.list-links") is not [var contents])
            return false;

        var anchors = page.QuerySelectorAll("[id], a[name]");
        if (ReadBlock(dateAnchor, "h2") is not { } date || Text(date) != datePassage ||
            HearingDate.Parse(datePassage, knownBy) != on ||
            ReadBlock(sessionAnchor, "h3") is not { } session ||
            !Regex.IsMatch(Text(session), @"(?:\A| [-–—] )Audition\b .+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            ReadBlock(paragraphAnchor, "p") is not { } paragraph)
            return false;

        if (ReadContentsLink(dateAnchor, date) is not { ParentElement: { } dateItem } || dateItem.ParentElement != contents ||
            ReadContentsLink(sessionAnchor, session) is not { ParentElement.ParentElement: { LocalName: "ul" } sessionList } ||
            sessionList.ParentElement != dateItem)
            return false;

        var precedingHeadings = content.QuerySelectorAll("h1, h2, h3, h4, h5, h6, p")
            .TakeWhile(block => block != paragraph).Where(block => block.LocalName != "p").ToArray();
        if (precedingHeadings.LastOrDefault() != session ||
            precedingHeadings.LastOrDefault(block => block.LocalName is "h1" or "h2") != date ||
            paragraph.ChildNodes.FirstOrDefault(node => node is IElement || node is IText && !string.IsNullOrWhiteSpace(node.TextContent))
                is not IElement { LocalName: "strong" } speaker)
            return false;

        var label = Text(speaker);
        if (label != speakerPassage || Regex.Match(label, @"\A(?:M\.|Mme\.?) ") is not { Success: true } salutation)
            return false;

        var name = label[salutation.Length..].Split(',', 2)[0].TrimEnd(' ', '.');
        var intervention = Text(paragraph);
        return string.Equals(name, SenateHearingAnalysisEnrichment.Normalize(holder), StringComparison.OrdinalIgnoreCase) &&
            intervention.StartsWith(label, StringComparison.Ordinal) &&
            Regex.IsMatch(intervention[label.Length..], @"\A\s*\.?\s*[-–—].*[\p{L}\p{N}]");

        IElement? ReadBlock(string anchor, string tag)
        {
            if (anchors.Where(element => element.Id == anchor ||
                    element.LocalName == "a" && element.GetAttribute("name") == anchor).Take(2).ToArray() is not [var target])
                return null;

            var block = target.Id == anchor && target.LocalName == tag ? target :
                target.LocalName == "a" && !target.HasAttribute("href") && Text(target).Length == 0 ? target.NextElementSibling : null;
            return block?.LocalName == tag && IsBlock(block) ? block : null;
        }

        IElement? ReadContentsLink(string anchor, IElement block) => contents.QuerySelectorAll("li > a[href]")
            .Where(item => item.GetAttribute("href") == $"#{anchor}").Take(2).ToArray() is [var entry] &&
            Text(entry) == Text(block) ? entry : null;

        bool IsBlock(IElement block) => block.ParentElement == content ||
            block.ParentElement is { LocalName: "div" } indent && indent.ParentElement == content && indent.ClassList.Contains("sh_indent");
    }

    private static string Text(INode node) => SenateHearingAnalysisEnrichment.Normalize(node.TextContent);
}
