using System.IO.Compression;
using System.Text.Json;
using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Npgsql;

namespace Demotrack.Core.Sources;

// Le Répertoire national des associations : numéro, titre, dates de création et de dissolution, siège.
// Seulement les associations dont le titre est cité ailleurs. Comme les réponses SIRENE, elles identifient un nom et ne créent pas de fiche.
internal sealed class Associations : Source
{
    internal const string Number = "rna";
    internal const string Created = "créée_le";

    internal override string Name => "associations";
    internal override string License => "Licence ouverte · Répertoire national des associations, ministère de l'Intérieur";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 2;
    // Combien d'associations sont citées comme employeur ou comme cliente, et combien ont un numéro RNA ou SIREN.
    internal static Task<(long Cited, long Numbered)> CountAsync(NpgsqlConnection db, string schema, CancellationToken token) => db.QuerySingleAsync<(long, long)>(new CommandDefinition($"""
        SELECT count(*), count(*) FILTER (WHERE o.siren IS NOT NULL OR EXISTS (SELECT FROM {schema}.org_member k JOIN core.org_mention m ON m.id = k.mention_id WHERE k.org_id = o.id AND m.source = 'associations'))
        FROM {schema}.org o WHERE o.sector = 'associatif' AND (EXISTS (SELECT FROM {schema}.episode e WHERE e.org_id = o.id AND e.kind IN ('activité professionnelle', 'conseil', 'direction'))
            OR EXISTS (SELECT FROM {schema}.org_member k JOIN core.participation t ON t.org_id = k.mention_id WHERE k.org_id = o.id AND t.role = '{Lobbying.Client}'))
        """, commandTimeout: 0, cancellationToken: token));

    internal override string Keeping => $"SELECT DISTINCT label FROM core.org_mention WHERE {Organizations.Unidentified}";

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var dataset = JsonDocument.Parse(await client.GetStringAsync("https://www.data.gouv.fr/api/1/datasets/repertoire-national-des-associations/", token));
        var resources = Items(dataset.RootElement, "resources").Select(r => r.Item).ToArray();
        // « import » : les associations sans démarche depuis 2009. « waldec » : toutes les autres.
        return [.. new[] { "waldec", "import" }.Select(kind => resources.Select(r => Text(r, "url")).OfType<string>()
            .Where(url => url.Contains($"/rna_{kind}_", StringComparison.Ordinal) && url.EndsWith(".zip", StringComparison.Ordinal)).Max(StringComparer.Ordinal) is { } latest
                ? new RemoteFile(kind, latest, DateOnly.ParseExact(latest[^12..^4], "yyyyMMdd"), Archived: true)
                : throw new InvalidDataException($"Fichier du répertoire des associations introuvable : {kind}."))];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var asked = edition.Kept.Select(label => OrgNames.Read(label).Key).Where(key => key.Length > 2).ToHashSet();
        using var zip = OpenZip(content);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".csv", StringComparison.Ordinal)).OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            using var reader = new StreamReader(entry.Open());
            var header = Cells(reader.ReadLine() ?? "");
            int Column(params string[] names) => names.Select(n => Array.IndexOf(header, n)).FirstOrDefault(i => i >= 0, -1);
            var (id, title, position, siret, town, post) = (Column("id"), Column("titre"), Column("position"), Column("siret"), Column("adrs_libcommune", "libcom"), Column("adrs_codeinsee", "adrs_codepostal"));
            // Le titre court n'est pas lu : « ADAC 37 » y désigne des anciens combattants, et ailleurs une agence du département.
            var (created, closed) = (Column("date_creat"), Column("date_disso"));
            if (new[] { id, title, position, siret, town, post, created }.Any(i => i < 0))
                throw new InvalidDataException("Les colonnes du répertoire des associations ont changé.");
            for (var number = 2; reader.ReadLine() is { } line; number++)
            {
                var cells = Cells(line);
                // Un objet social écrit sur plusieurs lignes coupe la ligne. R : remplacée par un nouveau numéro. S : supprimée.
                if (cells.Length != header.Length || cells[position] is "R" or "S")
                    continue;
                if (OrgNames.Read(cells[title]).Key is var key && asked.Contains(key))
                    yield return new OrgMention($"{key}:{cells[id]}", $"{entry.Name}, ligne {number}", $"{cells[title]}, {cells[town]}, RNA {cells[id]}", cells[title])
                    {
                        Identifiers = cells[siret].Length >= 9 ? [new(Number, cells[id]), new("siren", cells[siret][..9])] : [new(Number, cells[id])],
                        Attributes = Attributes((Organizations.Asked, key), ("nature_juridique", "9220"), ("commune", cells[town]),
                            ("departement", cells[post].Length == 5 ? Communes.Department(cells[post]) : null), (Created, Day(cells[created])), (Organizations.Closed, closed < 0 ? null : Day(cells[closed])))
                    };
            }
        }
    }

    // Le 1er janvier de l'an 1 veut dire que la date n'est pas connue.
    private static string? Day(string date) => date.Length == 10 && !date.StartsWith("0001", StringComparison.Ordinal) ? date : null;

    // Chaque valeur est entre guillemets, sans saut de ligne utile.
    private static string[] Cells(string line) => [.. line.TrimStart('\uFEFF').Split(line.Contains("\";\"", StringComparison.Ordinal) ? "\";\"" : ";").Select(c => c.Trim('"').Replace("\"\"", "\"").Trim())];
}
