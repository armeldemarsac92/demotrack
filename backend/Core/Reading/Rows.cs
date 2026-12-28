using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Llm;

namespace Demotrack.Core.Reading;

// Ce qu'un lecteur tire d'un fichier. Chaque ligne porte sa clé dans la source, son repère et son extrait.
// Le contenu, sans le repère ni l'extrait, donne l'empreinte de la ligne et son identifiant.
internal abstract record Row(string Key, string Locator, string Excerpt)
{
    // Le fichier qui contient cette pièce, quand ce n'est pas celui qui est lu.
    internal Guid Document { get; init; }

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal abstract string?[] Content(string source);

    internal string Hash(string source) => Ids.From(Content(source)).ToString("N");
    internal Guid Id(string source) => Ids.From(source, GetType().Name, Key, Hash(source));

    // Les clés sont triées : l'ordre d'écriture ne change pas l'empreinte.
    protected static string Write(IReadOnlyDictionary<string, string> values) => JsonSerializer.Serialize(
        new SortedDictionary<string, string>(values.ToDictionary(), StringComparer.Ordinal), JsonOptions);
    protected static string Write(IReadOnlyList<Identifier> values) => JsonSerializer.Serialize(
        values.OrderBy(i => i.Authority, StringComparer.Ordinal).ThenBy(i => i.Value, StringComparer.Ordinal)
            .Select(i => new { authority = i.Authority, value = i.Value }), JsonOptions);

    internal static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();
}

// Un identifiant ne vaut que pour l'autorité qui l'a donné.
internal sealed record Identifier(string Authority, string Value);

// Une date garde son texte d'origine et sa précision. Un texte illisible reste sans valeur.
internal sealed partial record SourceDate(string Raw, DateOnly? Value, string? Precision)
{
    internal static SourceDate? Parse(string? raw)
    {
        raw = raw?.Trim();
        if (string.IsNullOrEmpty(raw))
            return null;
        // Une heure ou un fuseau est écarté : « 2024-07-18T00:00:00.000+02:00 », « 2022-01-28+01:00 ».
        var text = DateTimePart().Replace(raw, "$1");
        foreach (var (format, precision) in Formats)
            if (DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
                return new(raw, value, precision);
        return new(raw, null, null);
    }

    private static readonly (string, string)[] Formats =
        [("yyyy-MM-dd", "day"), ("dd/MM/yyyy", "day"), ("dd-MM-yyyy", "day"), ("yyyy-MM", "month"), ("MM/yyyy", "month"), ("yyyy", "year")];

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2}|\d{2}/\d{2}/\d{4})[T +].*$")]
    private static partial Regex DateTimePart();
}

internal sealed record PersonMention(string Key, string Locator, string Excerpt, string RawName, string GivenNames, string FamilyName)
    : Row(Key, Locator, Excerpt)
{
    internal string? UsageName { get; init; }
    internal string? Civility { get; init; }
    internal string? Birth { get; init; }
    internal IReadOnlyList<Identifier> Identifiers { get; init; } = [];
    internal IReadOnlyDictionary<string, string> Attributes { get; init; } = None;
    internal string IdentifiersJson => Write(Identifiers);
    internal string AttributesJson => Write(Attributes);

    internal override string?[] Content(string source) =>
        [RawName, GivenNames, FamilyName, UsageName, Civility, Birth, IdentifiersJson, AttributesJson];

    // Les journaux ne doivent jamais contenir la date de naissance.
    public override string ToString() => $"PersonMention {Key}";
}

internal sealed record OrgMention(string Key, string Locator, string Excerpt, string Label) : Row(Key, Locator, Excerpt)
{
    internal string? Kind { get; init; }
    internal IReadOnlyList<Identifier> Identifiers { get; init; } = [];
    internal IReadOnlyDictionary<string, string> Attributes { get; init; } = None;
    internal string IdentifiersJson => Write(Identifiers);
    internal string AttributesJson => Write(Attributes);

    internal override string?[] Content(string source) => [Label, Kind, IdentifiersJson, AttributesJson];
}

// Une fonction exercée, une relation entre organismes ou un changement de nom.
internal sealed record Claim(string Key, string Locator, string Excerpt, string Kind) : Row(Key, Locator, Excerpt)
{
    // Le type du fait qui dit qu'une personne morale a cessé son activité, avec le « siret » de son siège.
    internal const string Closing = "cessation";
    // Le type du lien entre une société et celle qui consolide ses comptes. Il dure tant que le registre le déclare.
    internal const string Grouping = "groupe";
    // Le type du fait qui donne le secteur d'un organisme avant un changement de forme juridique.
    internal const string FormerSector = "secteur passé";
    // Le type du fait qui donne l'ancien nom d'un organisme, et l'attribut qui dit le suivant.
    internal const string Renaming = "changement de nom", NextName = "nom_suivant";
    // Un texte crée ou supprime l'organisme cité. « texte » : le numéro de ce texte.
    internal const string Created = "création", Abolished = "suppression";

    internal PersonMention? Person { get; init; }
    internal OrgMention? Org { get; init; }
    internal PersonMention? OtherPerson { get; init; }
    internal OrgMention? OtherOrg { get; init; }
    internal string? Title { get; init; }
    internal SourceDate? Starts { get; init; }
    internal SourceDate? Ends { get; init; }
    internal IReadOnlyDictionary<string, string> Attributes { get; init; } = None;
    internal string AttributesJson => Write(Attributes);

    internal override string?[] Content(string source) =>
        [Kind, Person?.Id(source).ToString(), Org?.Id(source).ToString(), OtherPerson?.Id(source).ToString(),
            OtherOrg?.Id(source).ToString(), Title, Starts?.Raw, Ends?.Raw, AttributesJson];
}

// Un objet public daté : scrutin, amendement, marché, action de lobbying, avis…
internal sealed record Activity(string Key, string Locator, string Excerpt, string Kind, string Title) : Row(Key, Locator, Excerpt)
{
    // L'état d'une activité que sa source a annulée : elle ne compte plus.
    internal const string Cancelled = "annulé";
    // La source corrige ses lignes après coup, et ses écritures successives sont toutes gardées.
    internal const string Versions = "versions";

    internal SourceDate? Starts { get; init; }
    internal SourceDate? Ends { get; init; }
    internal string? Status { get; init; }
    internal decimal? Amount { get; init; }
    internal Activity? Parent { get; init; }
    internal IReadOnlyDictionary<string, string> Details { get; init; } = None;
    internal string DetailsJson => Write(Details);

    internal override string?[] Content(string source) =>
        [Kind, Title, Starts?.Raw, Ends?.Raw, Status, Amount?.ToString(CultureInfo.InvariantCulture), Parent?.Id(source).ToString(), DetailsJson];
}

// Qui prend part à une activité : une personne ou un organisme.
internal sealed record Participation(string Key, string Locator, string Excerpt, Activity Activity, string Role) : Row(Key, Locator, Excerpt)
{
    // La valeur, ou son début avant une virgule, de qui est nommé sans avoir pris part au vote. Ce n'est pas un votant.
    internal const string NonVoter = "non-votant";
    // Le rôle de chacun, quand la source publie qui était là. Un excusé ou un absent n'a pas pris part.
    internal const string Present = "présent", Excused = "excusé", Absent = "absent";

    internal PersonMention? Person { get; init; }
    internal OrgMention? Org { get; init; }
    internal string? Value { get; init; }

    internal override string?[] Content(string source) =>
        [Activity.Id(source).ToString(), Role, Person?.Id(source).ToString(), Org?.Id(source).ToString(), Value];
}

// Un texte que lit le LLM : ses questions, puis les lignes à tirer des réponses. Meanwhile : celles à garder d'ici là.
internal sealed record ToRead(string Key, string Locator, int Year, string Title, IReadOnlyList<string> Lines) : Row(Key, Locator, "")
{
    internal const string Label = "à lire : ", Read = "lus : ", Unreadable = "illisibles : ", Waiting = "en attente";
    // Devant chaque compte. Vide pour un acte qui nomme quelqu'un : seuls ceux-là entrent dans la mesure des actes lus.
    internal string Scope { get; init; } = "";
    internal IReadOnlyList<Question> Questions { get; init; } = [];
    internal Func<IEnumerable<JsonElement>, IEnumerable<Row>> Rows { get; init; } = _ => [];
    internal IReadOnlyList<Row> Meanwhile { get; init; } = [];
    internal override string?[] Content(string source) => [Year.ToString()];
}

// Une ligne de la source écartée, avec sa raison. Seul le nombre par raison est gardé.
internal sealed record Rejection(string Key, string Locator, string Reason) : Row(Key, Locator, "")
{
    internal override string?[] Content(string source) => [Reason];
}
