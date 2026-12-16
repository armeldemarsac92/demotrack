using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Demotrack.Ingestion;

internal static partial class OfficialActReference
{
    internal static bool ValidIds(string? text, string? article) =>
        text is not null && article is not null && TextId().IsMatch(text) && ArticleId().IsMatch(article);

    public static string? Read(string url)
    {
        var link = OfficialReference().Match(url);
        var id = link.Groups["id"].Value;
        if (!link.Success)
        {
            link = LegacyReference().Match(url);
            if (!link.Success || ReadLegacyTextId(link.Groups["query"].Value) is not { } textId)
                return null;

            id = textId;
        }

        var fragment = link.Groups["fragment"].Value;
        if (!fragment.StartsWith("JORFARTI", StringComparison.OrdinalIgnoreCase))
            return id;

        if (!ArticleId().IsMatch(fragment))
            return null;

        return id.StartsWith("JORFTEXT", StringComparison.Ordinal) ? $"{id}#{fragment}"
            : id == fragment ? id : null;
    }

    private static string? ReadLegacyTextId(string query)
    {
        const string parameterName = "cidTexte";
        string? textId = null;
        foreach (var parameter in new QueryStringEnumerable(query))
        {
            if (!parameter.DecodeName().Span.Equals(parameterName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (textId is not null || !parameter.EncodedName.Span.SequenceEqual(parameterName)
                || !TextId().IsMatch(parameter.EncodedValue.Span))
                return null;

            textId = parameter.EncodedValue.ToString();
        }

        return textId;
    }

    [GeneratedRegex(@"\A(?i:https?://(?:(?:www\.)?legifrance\.gouv\.fr|www\.journal-officiel\.gouv\.fr))/" +
        @"(?:(?:jorf/id|jorf/texte_jo|loda/id)/(?<id>JORFTEXT[0-9]{12})|(?:jorf/id|jorf/article_jo)/(?<id>JORFARTI[0-9]{12}))" +
        @"/?(?:\?[^#\s]*)?(?:#(?<fragment>[^#\s]*))?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex OfficialReference();

    [GeneratedRegex(@"\A(?i:https?://www\.legifrance\.gouv\.fr)/affichTexte\.do\?(?<query>[^#\s]+)(?:#(?<fragment>[^#\s]*))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex LegacyReference();

    [GeneratedRegex(@"\AJORFTEXT[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex TextId();

    [GeneratedRegex(@"\AJORFARTI[0-9]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ArticleId();
}
