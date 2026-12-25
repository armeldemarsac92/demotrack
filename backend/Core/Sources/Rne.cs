using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Un élu du répertoire, tel qu'une ligne le donne. Places : les collectivités où il siège.
internal sealed record Elected(string Given, string Family, string Civility, string Birth, IReadOnlyList<string> Places)
{
    // La date de naissance ne doit apparaître dans aucun journal.
    public override string ToString() => "Elected";
}

// Répertoire national des élus. Il sert de référence de calcul : ses lignes ne deviennent pas des mentions et ne sont pas publiées.
internal sealed class Rne : Source
{
    internal override string Name => "rne";
    internal override string License => "Licence ouverte 2.0 · Répertoire national des élus, ministère de l'Intérieur";
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var dataset = JsonDocument.Parse(await client.GetStringAsync("https://www.data.gouv.fr/api/1/datasets/repertoire-national-des-elus-1/", token));
        var files = Items(dataset.RootElement, "resources").Select(r => r.Item)
            .Where(r => Text(r, "url")?.EndsWith(".csv", StringComparison.Ordinal) == true)
            .Select(r => new RemoteFile(Text(r, "id")!, Text(r, "url")!, SourceDate.Parse(Text(r, "last_modified"))?.Value, Archived: true))
            .OrderBy(f => f.ExternalId, StringComparer.Ordinal).ToArray();
        return files.Length > 0 ? files : throw new InvalidDataException("Aucun fichier dans le Répertoire national des élus.");
    }

    // Contrôle le fichier sans rien garder en base.
    internal override IEnumerable<Row> Read(Stream content, Edition edition) =>
        People(content).Select((_, i) => new Rejection($"{i}", $"ligne {i + 2}", "référence de calcul, non publiée"));

    internal static IEnumerable<Elected> People(Stream content)
    {
        using var reader = new StreamReader(content);
        var header = (reader.ReadLine() ?? "").Split(';');
        int Column(string name) => Array.IndexOf(header, name);
        var (family, given, sex, birth) = (Column("Nom de l'élu"), Column("Prénom de l'élu"), Column("Code sexe"), Column("Date de naissance"));
        // Un élu communautaire porte aussi le code de sa commune.
        var places = new[] { "Code de la commune", "Code de la commune de rattachement", "N° SIREN", "Code du canton", "Code de la région", "Code de la circonscription législative" }
            .Select(name => Array.IndexOf(header, name)).Where(i => i >= 0).ToArray();
        if (family < 0 || given < 0 || sex < 0 || birth < 0)
            throw new InvalidDataException("Les colonnes du Répertoire national des élus ont changé.");
        while (reader.ReadLine() is { } line)
        {
            // Quelques libellés d’EPCI sont entre guillemets, jamais avec un point-virgule : le contrôle du nombre de champs le garantit.
            var fields = line.Split(';');
            if (fields.Length != header.Length)
                throw new InvalidDataException("Une ligne du Répertoire national des élus est incomplète.");
            yield return new(fields[given], fields[family], fields[sex] == "F" ? "Mme" : "M.", fields[birth],
                [.. places.Where(i => fields[i].Length > 0).Select(i => $"{header[i].Replace(" de rattachement", "")} {fields[i]}")]);
        }
    }
}
