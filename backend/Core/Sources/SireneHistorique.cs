using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;
using Parquet;
using Parquet.Schema;

namespace Demotrack.Core.Sources;

// Les fichiers mensuels de l'Insee : les noms successifs des personnes morales, leur secteur avant un changement de forme juridique, et les sociétés reprises par une autre.
// Seulement les numéros SIREN déjà cités. Le format Parquet remplace le CSV, que l'Insee arrête en 2027.
// Le code d'activité n'est pas lu : le passage à la NAF 2025 ne change rien ici.
internal sealed class SireneHistorique : Source
{

    internal override string Name => "sirene-historique";
    internal override string License => "Licence ouverte 2.0 · Insee, base SIRENE";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 5;
    internal override string Keeping => "SELECT DISTINCT n->>'value' FROM core.org_mention, jsonb_array_elements(identifiers) n WHERE n->>'authority' = 'siren'";

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var dataset = JsonDocument.Parse(await client.GetStringAsync("https://www.data.gouv.fr/api/1/datasets/base-sirene-des-entreprises-et-de-leurs-etablissements-siren-siret/", token));
        var resources = Items(dataset.RootElement, "resources").Select(r => r.Item).ToArray();
        return [.. new[] { ("noms", "stockunitelegalehistorique-parquet.parquet"), ("successions", "stocketablissementlienssuccession-parquet.parquet") }.Select(file =>
            resources.Where(r => Text(r, "url")?.EndsWith(file.Item2, StringComparison.Ordinal) == true)
                .Select(r => new RemoteFile(file.Item1, Text(r, "url")!, SourceDate.Parse(Text(r, "last_modified"))?.Value, Archived: true)).MaxBy(f => f.PublishedOn)
            ?? throw new InvalidDataException($"Fichier SIRENE introuvable : {file.Item2}."))];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        // Un fichier Parquet se lit par morceaux, en se déplaçant : il lui faut un vrai fichier.
        using var file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 17, FileOptions.DeleteOnClose);
        content.CopyTo(file);
        file.Position = 0;
        using var reader = ParquetReader.CreateAsync(file).GetAwaiter().GetResult();
        foreach (var row in edition.ExternalId == "noms" ? Names(reader, edition.Kept) : Successions(reader, edition.Kept))
            yield return row;
    }

    // Une personne de droit étranger qui change de code a été reclassée par l'Insee : elle n'a pas changé de secteur.
    internal static bool ChangesSector(string past, string next) => Build.Sectors.Of(past) != Build.Sectors.Of(next) && !(past[0] == '3' && next[0] == '3');

    // Chaque nom porté puis quitté, et la cessation avec le siège de ce jour-là. Une période par changement, quel qu'il soit : celles qui se suivent sous le même nom n'en font qu'une.
    private static IEnumerable<Row> Names(ParquetReader reader, IReadOnlySet<string> kept)
    {
        var periods = new List<(string Siren, DateTime? From, DateTime? To, string Name, string? State, string? Seat, string? Nature)>();
        foreach (var group in Groups(reader))
        {
            var sirens = Column<string>(group, "siren");
            if (!sirens.Any(kept.Contains))
                continue;
            var (from, to, names) = (Column<DateTime?>(group, "dateDebut"), Column<DateTime?>(group, "dateFin"), Column<string?>(group, "denominationUniteLegale"));
            var (states, seats) = (Column<string?>(group, "etatAdministratifUniteLegale"), Column<string?>(group, "nicSiegeUniteLegale"));
            var natures = Column<string?>(group, "categorieJuridiqueUniteLegale");
            for (var i = 0; i < sirens.Length; i++)
                // Une personne physique n'a pas de dénomination.
                if (kept.Contains(sirens[i]) && !string.IsNullOrWhiteSpace(names[i]))
                    periods.Add((sirens[i], from[i], to[i], names[i]!.Trim(), states[i], seats[i], natures[i]));
        }
        foreach (var company in periods.GroupBy(p => p.Siren))
        {
            var history = company.OrderBy(p => p.From ?? DateTime.MinValue).ToArray();
            if (history[^1] is { State: "C", To: null, Seat: { } seat } last && Day(last.From) is { } closed)
                yield return new Claim($"cessation:{company.Key}", $"siren {company.Key}, dateDebut {closed}", $"SIREN {company.Key} : cessation le {closed}, siège {seat}", Claim.Closing)
                {
                    Starts = SourceDate.Parse(closed), Attributes = Attributes(("siren", company.Key), ("siret", company.Key + seat))
                };
            // Une période sans forme connue ne dit rien.
            var sectors = history.Select(p => (p.To, Sector: p.Nature is null ? null : Build.Sectors.Of(p.Nature), p.Nature)).Where(p => p.Sector is not null).ToArray();
            foreach (var (past, next) in sectors.Zip(sectors.Skip(1)))
                if (ChangesSector(past.Nature!, next.Nature!) && Day(past.To) is { } changed)
                    yield return new Claim($"secteur:{company.Key}:{changed}", $"siren {company.Key}, dateFin {changed}", $"SIREN {company.Key} : organisme {past.Sector} jusqu'au {changed}, puis {next.Sector}", Claim.FormerSector)
                    {
                        Title = past.Sector, Ends = SourceDate.Parse(changed), Attributes = Attributes(("siren", company.Key), (Claim.NextName, history[^1].Name))
                    };
            for (var (first, i) = (0, 1); i < history.Length; i++)
            {
                if (Plain(history[i].Name) == Plain(history[i - 1].Name))
                    continue;
                var (start, end) = (Day(history[first].From), Day(history[i - 1].To));
                first = i;
                if (end is not null)
                    yield return new Claim($"nom:{company.Key}:{end}", $"siren {company.Key}, dateFin {end}", $"SIREN {company.Key} : « {history[i - 1].Name} » jusqu'au {end}, puis « {history[i].Name} »", Claim.Renaming)
                    {
                        Title = history[i - 1].Name, Starts = SourceDate.Parse(start), Ends = SourceDate.Parse(end), Attributes = Attributes(("siren", company.Key), (Claim.NextName, history[i].Name))
                    };
            }
        }
    }

    // Les établissements passés d'une société à une autre. Le calcul ne garde que les sièges de sociétés qui cessent.
    private static IEnumerable<Row> Successions(ParquetReader reader, IReadOnlySet<string> kept)
    {
        foreach (var group in Groups(reader))
        {
            var (before, after) = (Column<string>(group, "siretEtablissementPredecesseur"), Column<string>(group, "siretEtablissementSuccesseur"));
            var on = Column<DateTime?>(group, "dateLienSuccession");
            for (var i = 0; i < before.Length; i++)
                if (before[i][..9] is var old && after[i][..9] is var successor && old != successor && kept.Contains(old) && kept.Contains(successor))
                    yield return new Claim($"succession:{before[i]}:{after[i]}:{Day(on[i])}", $"siret {before[i]}, successeur {after[i]}", $"Établissement {before[i]} du SIREN {old} repris par le SIREN {successor} le {Day(on[i])}", "succession")
                    {
                        Starts = SourceDate.Parse(Day(on[i])), Attributes = Attributes(("siren", successor), ("siren_remplacé", old), ("siret", before[i]))
                    };
        }
    }

    // « D C N S » et « DCNS » sont le même nom.
    private static string Plain(string name) => Build.Names.Label(name).Replace(" ", "");

    // Le 1er janvier 1900 veut dire que la date n'est pas connue.
    private static string? Day(DateTime? date) => date is { Year: > 1900 } known ? known.ToString("yyyy-MM-dd") : null;

    private static IEnumerable<(ParquetRowGroupReader Reader, DataField[] Fields)> Groups(ParquetReader reader)
    {
        for (var i = 0; i < reader.RowGroupCount; i++)
        {
            using var group = reader.OpenRowGroupReader(i);
            yield return (group, reader.Schema.GetDataFields());
        }
    }

    private static T[] Column<T>((ParquetRowGroupReader Reader, DataField[] Fields) group, string name)
    {
        var field = group.Fields.FirstOrDefault(f => f.Name == name) ?? throw new InvalidDataException($"Colonne SIRENE absente : {name}.");
        return (T[])group.Reader.ReadColumnAsync(field).GetAwaiter().GetResult().Data;
    }
}
