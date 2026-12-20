using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Demotrack.Ingestion;

internal sealed partial class EmployerAffiliationConnector
{
    // These labels navigate the public site; role and publisher interpretation belong to the documentary reading.
    private static bool IsLegalLabel(string label) => label.ToLowerInvariant() is
        "mentions légales" or "mentions legales" or "informations légales" or "informations legales";

    private static bool IsTeamLabel(string label) => label.ToLowerInvariant() is
        "équipe" or "equipe" or "notre équipe" or "notre equipe" or "l'équipe" or "l'equipe";

    private static IElement? TeamSection(IDocument document, string fragment)
    {
        if (fragment.Length != 0)
        {
            var id = Uri.UnescapeDataString(fragment[1..]);
            var targets = document.QuerySelectorAll("[id]").Where(element => element.Id == id && IsEditorial(element)).ToArray();
            return targets is [var section] && section.Matches("section") ? section : null;
        }
        var headings = document.QuerySelectorAll("h1").Where(heading => IsEditorial(heading) &&
            IsTeamLabel(Normalize(EditorialText(heading)))).ToArray();
        return headings is [var title] ? title.Closest("section, main") ?? document.Body : null;
    }

    private const string NonEditorial = "aside, footer, nav, [role='navigation'], [role='complementary'], " +
        "[hidden], [aria-hidden='true'], blockquote, q, template, script, style, noscript, svg, button";
    private const string BlockText = "address, article, br, dd, div, dl, dt, figcaption, figure, " +
        "h1,h2,h3,h4,h5,h6, hr, li, main, ol, p, pre, section, table, td, th, tr, ul";

    private static bool IsEditorial(IElement element) => element.Closest(NonEditorial) is null;

    private static string EditorialText(IElement root, Func<IElement, bool>? exclude = null)
    {
        var text = new StringBuilder();
        Append(root);
        return Whitespace().Replace(text.ToString(), " ").Trim();

        void Append(INode node, int depth = 0)
        {
            if (depth > 128)
                throw new InvalidDataException("Le contenu du site employeur dépasse les limites de lecture.");
            if (node is IText value)
                text.Append(value.Data);
            else if (node is IElement element)
            {
                if (element != root && (element.Matches(NonEditorial) || exclude?.Invoke(element) == true))
                {
                    text.Append(' ');
                    return;
                }
                var block = element.Matches(BlockText);
                if (block)
                    text.Append(' ');
                INode? previous = null;
                foreach (var child in node.ChildNodes)
                {
                    if (previous is IElement && child is IElement)
                        text.Append(' ');
                    Append(child, depth + 1);
                    previous = child;
                }
                if (block)
                    text.Append(' ');
            }
        }
    }

    private static string Normalize(string value) => Whitespace().Replace(value.Normalize(NormalizationForm.FormC)
        .Replace('’', '\'').Replace('‐', '-').Replace('‑', '-'), " ").Trim();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex PublicationTimestamp();
}
