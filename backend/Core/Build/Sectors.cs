using System.Text.Json;
using Demotrack.Core.Llm;
using Npgsql;

namespace Demotrack.Core.Build;

// Proof : la mention qui atteste le secteur. Vide quand il est déduit du nom.
internal sealed record Sector(string Name, bool Established, string Reason, Guid? Proof);

// Public, privé, associatif ou international, d'après la forme juridique. À défaut, d'après le nom, lu par le LLM : le secteur est alors probable.
internal static class Sectors
{
    internal const string Version = "secteur-2";
    private const string Unknown = "inconnu";
    private const int MostLabels = 5;
    private static readonly string[] All = ["public", "privé", "associatif", "international"];
    private const string Request = "On te donne le nom d'un organisme cité dans une déclaration d'intérêts d'élu ou de responsable public, parfois écrit de plusieurs façons. Dis "
        + "son secteur d'après sa forme juridique la plus probable.";
    private const string Public = "- public : État, ministère, collectivité, intercommunalité, syndicat de communes, établissement public, même industriel et commercial (EPIC), "
        + "service, mission ou poste diplomatique d'un ministère, hôpital public, université, école ou lycée public, "
        + "SDIS, CCAS, caisse des écoles, office public de l'habitat, groupement d'intérêt public, autorité administrative.";
    private const string Private = "- privé : société commerciale ou civile, y compris société d'économie mixte, société publique locale et entreprise publique constituée en "
        + "société, cabinet, exploitation agricole, coopérative, banque, assurance, clinique, travailleur indépendant.";
    private const string Instructions = $"""
        {Request}
        {Public}
        {Private}
        - associatif : association, fondation, syndicat professionnel ou de salariés, mutuelle, parti politique, fédération, club, comité, association d'élus,
          ordre professionnel.
        - international : organisation internationale, institution européenne, État étranger.
        - inconnu : le nom ne permet pas de trancher, désigne un métier ou un ensemble d'organismes et non un seul, ou une caisse de sécurité sociale.
        Une erreur coûte plus que « inconnu ».
        """;
    private static readonly string Schema = $$"""{"type":"object","properties":{"choix":{"type":"string","enum":{{JsonSerializer.Serialize(All.Append(Unknown))}} } },"""
        + "\"required\":[\"choix\"],\"additionalProperties\":false}";

    // La nature juridique d'abord, puis l'annuaire officiel qui décrit l'organisme.
    internal static Sector? Read(OrganizationCard card)
    {
        foreach (var established in new[] { true, false })
            if (Common(card.Members.Where(m => m.Established == established).Select(m => m.Mention), established, "d’après sa forme juridique") is { } sector)
                return sector;
        if (card.Members.FirstOrDefault(m => m.Mention.Attributes.ContainsKey("secteur")) is { } told)
            return new(told.Mention.Attributes["secteur"], told.Established, "dit par la source qui décrit l’organisme", told.Mention.Id);
        if (card.Members.FirstOrDefault(m => m.Mention.Kind is not null && m.Mention.Identifiers is [{ Authority: not "siren" }, ..]
            || m.Mention.Identifiers.Any(n => n.Authority.StartsWith("insee:", StringComparison.Ordinal))) is { } listed)
            return new("public", listed.Established, "service de l’État ou collectivité", listed.Mention.Id);
        return null;
    }

    // Sinon ce que dit le nom. Ses homonymes au répertoire ne décident jamais seuls : des entreprises s'appellent « Ministère » ou « Retraite » (#656).
    // Une société a un nom propre : un nom commun n'en désigne aucune.
    internal static Sector? Read(OrganizationCard card, IReadOnlyDictionary<string, string?> answers)
    {
        if (Read(card) is { } sector)
            return sector;
        if (Ask(card) is not { } question || Valid(answers.GetValueOrDefault(question.Sha256)) is not { } name || card.Common && name == "privé")
            return null;
        return Common(card.Candidates, false, "déduit du nom, comme tous les organismes de ce nom au répertoire") is { } same && same.Name == name ? same
            : new(name, false, "déduit du nom par un modèle de langage", null);
    }

    // Le nom à classer, si son envoi est permis. Le nom déclaré par un responsable passe avant celui du Journal officiel.
    internal static Question? Ask(OrganizationCard card)
    {
        var mentions = card.Members.Select(m => m.Mention).ToArray();
        var labels = mentions.Where(m => m.Sendable).GroupBy(m => m.Citing is null).OrderBy(g => g.Key).Take(1).SelectMany(g => g)
            .Select(m => m.Label).Distinct().Order(StringComparer.Ordinal).Take(MostLabels).ToArray();
        return labels.Length == 0 || Organization.Names(mentions, labels) ? null
            : new(Version, Instructions, string.Join('\n', labels), Schema, 600) { Effort = "low" };
    }

    // Une question par nom sans secteur connu. Le calcul n'en pose aucune : il se sert des réponses déjà là.
    internal static async Task<Asked> AskAsync(NpgsqlDataSource database, IBatchProvider provider, TimeProvider clock, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var cards = Organizations.Build((await Inputs.LoadAsync(db, token)).Organizations, await Overrides.LoadAsync(db, token));
        return await new Batches(database, provider, clock).AskAsync([.. cards.Where(c => Read(c) is null).Select(Ask).OfType<Question>()], token);
    }

    internal static string? Valid(string? answer) => All.Contains(answer) ? answer : null;

    // Le secteur de toutes ces mentions, si elles n'en ont qu'un.
    private static Sector? Common(IEnumerable<Organization> mentions, bool established, string reason)
    {
        var natures = mentions.Where(m => m.Attributes.ContainsKey("nature_juridique")).ToLookup(m => Of(m.Attributes["nature_juridique"]));
        return natures.Count == 1 && natures.Single() is { Key: { } only } proofs
            ? new(only, established, reason, proofs.OrderByDescending(m => m.LastSeen).ThenBy(m => m.Id).First().Id) : null;
    }

    // Les catégories juridiques de l'Insee, par leurs premiers chiffres. Les régimes de protection sociale et les formes étrangères rares restent sans réponse.
    internal static string? Of(string nature) => nature switch
    {
        "3205" or "3210" or "3110" => "international",
        "3120" or "3220" => "privé",
        ['4' or '7', ..] => "public",
        ['5' or '6', ..] or ['9', '1' or '9', ..] => "privé",
        ['8', '2' or '3' or '4', ..] or ['9', '2' or '3', ..] => "associatif",
        _ => null
    };
}
