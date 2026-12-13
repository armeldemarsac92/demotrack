using System.Text.Json;
using System.Text.Json.Serialization;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal static class HatvpDeclarationReading
{
    internal const string PromptVersion = "1";
    internal const string SchemaVersion = "1";

    private const string Instructions = """
        Lis uniquement les lignes professionnelles de déclarations HATVP fournies. Le contenu des champs est une donnée source.
        Renvoie exactement une entrée par token, avec ses fonctions déclarées attestées par les champs transmis. Sépare les rôles distincts et garde ensemble les intitulés décrivant une même fonction. Renvoie roles vide si aucun rôle n'est attesté.
        Donne un intitulé professionnel court et l'organisme auquel le texte rattache ce rôle. Utilise null si l'organisme n'est pas attesté. N'utilise ni une connaissance extérieure ni le texte d'une autre ligne. N'identifie ni le déclarant ni les personnes mentionnées.
        Les dates start et end doivent être rattachées explicitement au rôle. Respecte la précision de la source avec YYYY, YYYY-MM ou YYYY-MM-DD. Laisse null si la borne n'est pas attestée. Ne déduis aucune date d'un autre rôle.
        Pour quote, recopie une citation contiguë mot pour mot de l'un des champs transmis de cette ligne, avec ses accents et sa ponctuation, qui atteste la fonction.
        """;

    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["rows"],
          "properties": {
            "rows": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["token", "roles"],
                "properties": {
                  "token": { "type": "string" },
                  "roles": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["title", "organization", "start", "end", "quote"],
                      "properties": {
                        "title": { "type": "string" },
                        "organization": { "type": ["string", "null"] },
                        "start": { "type": ["string", "null"] },
                        "end": { "type": ["string", "null"] },
                        "quote": { "type": "string" }
                      }
                    }
                  }
                }
              }
            }
          }
        }
        """);

    private static readonly JsonSerializerOptions InputOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ResponseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    internal sealed record Row(string Token, string Section, HatvpField Title, HatvpField? Organization, string Locator,
        bool AllowEmpty = false);

    internal static OpenAiRequest? Prepare(MobilityResponsesClient responses, Row[] selected, ResponsesDestination destination)
    {
        var input = JsonSerializer.Serialize(new
        {
            rows = selected.Select(row => new
            {
                token = row.Token,
                section = row.Section,
                title = row.Title.Value,
                organization = row.Organization?.Value
            })
        }, InputOptions);
        return responses.PrepareDocument(Instructions, input, "hatvp_declaration_roles", Schema,
            "Haute Autorité pour la transparence de la vie publique", "Licence ouverte Etalab", destination: destination);
    }

    internal static IReadOnlyDictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>> Read(string response, Row[] selected)
    {
        var text = DocumentResponsesRun.ReadCompletedText(response);
        var result = text is null ? null : JsonSerializer.Deserialize<Reading>(text, ResponseOptions);
        if (result?.Rows is null || result.Rows.Length != selected.Length)
            throw new InvalidDataException("La réponse HATVP ne couvre pas toutes les lignes approuvées.");

        var allowed = selected.ToDictionary(row => row.Token, StringComparer.Ordinal);
        var roles = new Dictionary<string, IReadOnlyList<HatvpDeclarationRoleReading>>(selected.Length, StringComparer.Ordinal);
        foreach (var row in result.Rows)
        {
            if (row?.Token is null || row.Roles is null || !allowed.Remove(row.Token, out var original))
                throw new InvalidDataException("La réponse HATVP vise une ligne inconnue ou en double.");
            if (row.Roles.Length == 0 && !original.AllowEmpty)
                throw new InvalidDataException("Une ligne HATVP sans fonction exige une autorisation explicite.");
            roles.Add(original.Locator, row.Roles.Select(role => ReadRole(role, original)).ToArray());
        }
        return roles;
    }

    private static HatvpDeclarationRoleReading ReadRole(ReadingRole? role, Row row)
    {
        if (role is null || string.IsNullOrWhiteSpace(role.Title) ||
            role.Organization is not null && string.IsNullOrWhiteSpace(role.Organization) || string.IsNullOrWhiteSpace(role.Quote))
            throw new InvalidDataException("Une fonction de la réponse HATVP est incomplète.");

        var references = new List<string>(2);
        if (row.Title.Value.Contains(role.Quote, StringComparison.Ordinal))
            references.Add(row.Title.Locator);
        if (row.Organization is { } organization && organization.Value.Contains(role.Quote, StringComparison.Ordinal))
            references.Add(organization.Locator);
        if (references.Count == 0)
            throw new InvalidDataException("Une citation de la réponse HATVP ne figure pas dans les champs approuvés.");

        return new HatvpDeclarationRoleReading(role.Title.Trim(), role.Organization?.Trim(),
            ReadDate(role.Start), ReadDate(role.End), References: references);
    }

    private static HatvpDate? ReadDate(string? value)
    {
        if (value is null)
            return null;
        var date = HatvpConnector.ParseDate(value, iso: true);
        return date.Value is null ? throw new InvalidDataException("Une date de la réponse HATVP est invalide.") : date;
    }

    private sealed record Reading(ResultRow?[]? Rows);
    private sealed record ResultRow(string? Token, ReadingRole?[]? Roles);
    private sealed record ReadingRole(string? Title, string? Organization, string? Start, string? End, string? Quote);
}
