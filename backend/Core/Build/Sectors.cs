using System.Text.Json;
using Demotrack.Core.Llm;

namespace Demotrack.Core.Build;

// Public, privé, associatif ou international, d'après la forme juridique. À défaut, d'après le nom, lu par le LLM : le secteur est alors probable.
internal static class Sectors
{
    internal const string Version = "secteur-1";
    private const string Unknown = "inconnu";
    private const int MostLabels = 5;
    private static readonly string[] All = ["public", "privé", "associatif", "international"];
    private const string Instructions = """
        On te donne le nom d'un organisme cité dans une déclaration d'intérêts d'élu ou de responsable public, parfois écrit de plusieurs façons. Dis son secteur d'après sa forme juridique la plus probable.
        - public : État, ministère, collectivité, intercommunalité, syndicat de communes, établissement public, hôpital public, université, école ou lycée public, SDIS, CCAS, caisse des écoles, office public de l'habitat, groupement d'intérêt public, autorité administrative.
        - privé : société commerciale ou civile, y compris société d'économie mixte, société publique locale et entreprise publique constituée en société, cabinet, exploitation agricole, coopérative, banque, assurance, clinique, travailleur indépendant.
        - associatif : association, fondation, syndicat professionnel ou de salariés, mutuelle, parti politique, fédération, club, comité, association d'élus.
        - international : organisation internationale, institution européenne, État étranger.
        - inconnu : le nom ne permet pas de trancher, ou désigne un métier et non un organisme.
        Une erreur coûte plus que « inconnu ».
        """;
    private static readonly string Schema = $$"""{"type":"object","properties":{"choix":{"type":"string","enum":{{JsonSerializer.Serialize(All.Append(Unknown))}} } },"required":["choix"],"additionalProperties":false}""";

    // La nature juridique d'abord, puis l'annuaire officiel qui décrit l'organisme. Plusieurs candidats du même secteur le donnent aussi.
    internal static (string? Sector, bool Established) Read(OrganizationCard card)
    {
        foreach (var established in new[] { true, false })
            if (Common(card.Members.Where(m => m.Established == established).Select(m => m.Mention.Attributes.GetValueOrDefault("nature_juridique")).OfType<string>()) is { } sector)
                return (sector, established);
        if (card.Members.FirstOrDefault(m => m.Mention.Kind is not null && m.Mention.Identifiers is [{ Authority: not "siren" }, ..] || m.Mention.Identifiers.Any(n => n.Authority.StartsWith("insee:", StringComparison.Ordinal))) is { } listed)
            return ("public", listed.Established);
        return (Common(card.Candidates), false);
    }

    // Le nom à classer, si son envoi est permis.
    internal static Question? Ask(OrganizationCard card)
    {
        var mentions = card.Members.Select(m => m.Mention).ToArray();
        var labels = mentions.Where(m => m.Sendable).Select(m => m.Label).Distinct().Order(StringComparer.Ordinal).Take(MostLabels).ToArray();
        return labels.Length == 0 || Organization.Names(mentions, labels) ? null
            : new(Version, Instructions, string.Join('\n', labels), Schema, 600) { Effort = "low" };
    }

    internal static string? Valid(string? answer) => All.Contains(answer) ? answer : null;

    private static string? Common(IEnumerable<string> natures) => natures.Select(Of).Distinct().Take(2).ToArray() is [{ } only] ? only : null;

    // Les catégories juridiques de l'Insee, par leurs premiers chiffres. Les régimes de protection sociale et les formes étrangères rares restent sans réponse.
    private static string? Of(string nature) => nature switch
    {
        "3205" or "3210" or "3110" => "international",
        "3120" or "3220" => "privé",
        ['4' or '7', ..] => "public",
        ['5' or '6', ..] or ['9', '1' or '9', ..] => "privé",
        ['8', '2' or '3' or '4', ..] or ['9', '2' or '3', ..] => "associatif",
        _ => null
    };
}
