using System.IO.Compression;
using System.Text.Json;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;

namespace Demotrack.Core.Collect;

// Un fichier proposé par un producteur. Archived : l'adresse désigne un contenu qui ne change plus,
// il n'est donc téléchargé qu'une fois.
internal sealed record RemoteFile(string ExternalId, string Url, DateOnly? PublishedOn = null, bool Archived = false);

// L'édition en cours de lecture.
internal sealed record Edition(string ExternalId, string Url, DateOnly Date)
{
    // Les numéros à garder, pour une source qui en demande.
    internal IReadOnlySet<string> Kept { get; init; } = new HashSet<string>();
}

// Un connecteur : où sont les fichiers, sous quelle licence, à quel rythme les contrôler et comment les lire.
internal abstract class Source
{
    internal abstract string Name { get; }
    internal abstract string License { get; }
    internal virtual TimeSpan Every => TimeSpan.FromDays(1);

    // L'accord d'Armel pour envoyer cette source au LLM, daté dans docs/catalogue-des-sources.md.
    internal virtual bool Sendable => false;

    // Ses organismes sont des employeurs déclarés : le nom du déclarant ne part jamais au LLM.
    internal virtual bool Employers => false;

    // Faux : ses personnes n'ont une fiche que si une autre source les cite.
    internal virtual bool CreatesPeople => true;

    // Le temps laissé au producteur avant chaque requête.
    internal virtual TimeSpan Pause => TimeSpan.Zero;

    internal abstract Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token);

    // Pour un fichier que son adresse ne suffit pas à ouvrir, comme une partie d'une archive. Vide : l'adresse est téléchargée.
    internal virtual Task<Stream>? OpenAsync(HttpClient client, RemoteFile file, CancellationToken token) => null;

    // À augmenter quand la lecture change : les lignes sont effacées et les fichiers conservés sont relus.
    internal abstract int ReaderVersion { get; }

    // Un fichier trop grand pour être gardé ligne à ligne : cette requête donne les numéros qui intéressent.
    // La liste s'allonge chaque nuit, la dernière édition est donc toujours relue.
    internal virtual string? Keeping => null;

    // Une partie de cette source est lue par le LLM : un fichier est relu quand il attend des réponses, ou quand Keeping a changé. Cette relecture remplace la précédente.
    internal virtual bool Asks => false;

    // Une mention est rendue avant les faits qui la citent, une activité avant ses participants.
    internal abstract IEnumerable<Row> Read(Stream content, Edition edition);

    // Date d'édition écrite dans le fichier, quand l'adresse ne la donne pas.
    internal virtual DateOnly? PublishedOn(Stream content) => null;

    protected static ZipArchive OpenZip(Stream content)
    {
        var copy = new MemoryStream();
        content.CopyTo(copy);
        return new(copy, ZipArchiveMode.Read);
    }

    protected static JsonDocument Parse(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return JsonDocument.Parse(stream);
    }

    // Lecture du JSON : une valeur absente ou vide vaut null.
    protected static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.String or JsonValueKind.Number && value.ToString().Trim() is { Length: > 0 } text ? text : null;

    protected static IEnumerable<(JsonElement Item, int Index)> Items(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select((item, index) => (item, index)) : [];

    protected static IEnumerable<string> Strings(JsonElement element, string name) =>
        Items(element, name).Select(i => i.Item.ToString().Trim()).Where(s => s.Length > 0);

    // Seules les valeurs présentes sont gardées.
    protected static IReadOnlyDictionary<string, string> Attributes(params ReadOnlySpan<(string Name, string? Value)> values)
    {
        var kept = new Dictionary<string, string>();
        foreach (var (name, value) in values)
            if (!string.IsNullOrWhiteSpace(value))
                kept.Add(name, value);
        return kept;
    }
}

// Une source interrogée question par question, d'après ce que les autres ont donné.
internal abstract class LookupSource : Source
{
    internal sealed override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>([]);

    // Ce qu'il faut demander, lu en base.
    internal virtual string Asking => $"SELECT DISTINCT label || coalesce(' (' || (attributes->>'{Build.Organizations.Seat}') || ')', '') FROM core.org_mention WHERE {Build.Organizations.Unidentified} AND label <> ''";

    // Au bout de combien de temps reposer la question. Vide : jamais.
    internal virtual TimeSpan? Renew => null;

    internal abstract IEnumerable<RemoteFile> Lookups(IEnumerable<string> asked);
}

internal static class Registry
{
    internal static readonly IReadOnlyList<Source> Sources = [new Dila(), new Hatvp(), new Deports(), new Assemblee(), new ScrutinsAssemblee(), new ReunionsAssemblee(), new DossiersLegislatifs(), new AmendementsAssemblee(), new AmendementsArchives(), new AmendementsSenat(), new QuestionsAssemblee(), new QuestionsSenat(), new InterventionsAssemblee(), new DebatsAssemblee(), new InterventionsSenat(), new Lobbying(), new Marches(), new Senat(), new SenatTableaux(), new ConseillersRegionaux(), new ScrutinsSenat(), new ParlementEuropeen(), new TextesEuropeens(), new VotesEuropeens(), new QuestionsEuropeennes(), new InterventionsEuropeennes(), new AmendementsEuropeens(), new Jorf(), new Rne(), new Communes(), new Operateurs(), new Entreprises(), new Bodacc(), new Associations(), new ComptesAssociations(), new ComptesSocietes(), new SireneHistorique(), new Groupes(), new RegistreEuropeen(), new AccreditationsEuropeennes(), new RencontresCommission(), new Agendas(), new ConseilDesMinistres(), new BiographiesElysee(), new BiographiesEcologie(), new BiographiesBercy(), new RapportsAnnuels()];
}
