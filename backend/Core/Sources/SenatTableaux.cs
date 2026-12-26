using System.Text;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les tableaux que le Sénat publie à côté de son export SQL : mêmes sénateurs, mêmes mandats, mêmes numéros. Ils suffisent quand l'export est vide.
internal sealed class SenatTableaux : Source
{
    private const string People = "ODSEN_GENERAL";
    private const string Mandates = "ODSEN_ELUSEN";
    private const string Committees = "ODSEN_COMS";
    private const string Groups = "ODSEN_HISTOGROUPES";

    internal override string Name => "senat-tableaux";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override int ReaderVersion => 3;

    // La licence demande la date de mise à jour : le serveur la donne avec chaque fichier.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var files = new List<RemoteFile>();
        foreach (var name in new[] { People, Mandates, Committees, Groups })
        {
            var url = $"https://data.senat.fr/data/senateurs/{name}.csv";
            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url), token);
            head.EnsureSuccessStatusCode();
            files.Add(new(name, url, head.Content.Headers.LastModified is { } on ? DateOnly.FromDateTime(on.DateTime) : null));
        }
        return files;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var people = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        var organizations = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        var senate = new OrgMention("senat", "en-tête", "Sénat", "Sénat") { Kind = "assemblée", Identifiers = [Dila.Senate] };
        if (edition.ExternalId == Mandates)
            yield return senate;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (place, row) in Lines(content))
        {
            // Le tableau des groupes ne donne pas la civilité, et nomme autrement ces colonnes.
            var (usual, civility) = edition.ExternalId == Groups ? ("", null) : (" usuel", row("Qualité"));
            if (row("Matricule") is not { } id || row($"Prénom{usual}") is not { } given || row($"Nom{usual}") is not { } family)
            {
                yield return new Rejection(place, place, "sénateur sans matricule ou sans nom");
                continue;
            }
            if (!people.TryGetValue(id, out var person))
            {
                people.Add(id, person = new($"{edition.ExternalId}:{id}", place, $"{civility} {given} {family}, matricule {id}".Trim(), $"{given} {family}", given, family)
                {
                    Civility = civility, Identifiers = [new("senat", id)],
                    Birth = edition.ExternalId == People ? Day("Date naissance") : null,
                    Attributes = Attributes(("profession", edition.ExternalId == People ? row("Description de la profession") : null), ("page", Senat.Page(family, given, id)))
                });
                yield return person;
            }
            if (edition.ExternalId == Mandates)
                yield return Fact("elusen", "Identifiant mandat", "mandat", senate, "Sénateur", "Date de début de mandat", "Date de fin de mandat", row("Commentaire") ?? row("Motif début de mandat"), row("Motif fin de mandat"));
            else if (edition.ExternalId == Committees)
            {
                // Une commission mixte paritaire n'a pas de nom ici.
                if (row("Nom commission") is not { } name || !Names(name) || row("Type commission") is not { } type || type == "Commission mixte paritaire")
                {
                    yield return new Rejection(place, place, "commission sans nom");
                    continue;
                }
                if (!organizations.TryGetValue(name, out var committee))
                    yield return organizations[name] = committee = new($"commission:{name}", place, name, Whole(name))
                    {
                        Kind = "organe parlementaire", Identifiers = [new("senat:organe", name)], Attributes = Attributes(("type", type))
                    };
                // Une ligne par fonction : l'appartenance s'y répète.
                if (seen.Add(row("Id d'appartenance") ?? place))
                    yield return Fact("memcom", "Id d'appartenance", "fonction parlementaire", committee, "Membre", "Début d'appartenance", "Fin d'appartenance");
                if (row("Fonction") is { } title)
                    yield return Fact("fonmemcom", "Id de fonction", "fonction parlementaire", committee, title, "Début de fonction", "Fin de fonction");
            }

            else if (edition.ExternalId == Groups)
            {
                // Le code suit le groupe quand il change de nom. Le Sénat ne donne que son nom actuel, ou le dernier.
                if (row("Code du groupe politique") is not { } code || row("Nom court du groupe politique") is not { } name)
                {
                    yield return new Rejection(place, place, "groupe sans nom");
                    continue;
                }
                if (!organizations.TryGetValue(code, out var group))
                    yield return organizations[code] = group = new($"groupe:{code}", place, name, Assemblee.GroupName(name))
                    {
                        Kind = "organe parlementaire", Identifiers = [new("senat:groupe", code)], Attributes = Attributes(("type", Assemblee.Group))
                    };
                // Une appartenance ancienne n'a parfois pas de date de début : les périodes « Membre », datées, la remplacent.
                var dated = row("Date de début d'appartenance") is not null;
                if (dated && seen.Add($"{id}:{row("Id appartenance")}"))
                    yield return Fact("memgrppol", "Id appartenance", "fonction parlementaire", group, "Membre", "Date de début d'appartenance", "Date de fin d'appartenance");
                if (row("Nom court fonction") is { } title && (!dated || title != "Membre"))
                    yield return Fact("fonmemgrppol", "Id fonction occupée", "fonction parlementaire", group, title, "Date de début de la fonction", "Date de fin de la fonction");
            }

            string? Day(string column) => row(column)?.Split(' ')[0];
            Row Fact(string table, string number, string kind, OrgMention organization, string title, string starts, string ends, string? entry = null, string? exit = null)
            {
                var (from, to) = (SourceDate.Parse(Day(starts)), SourceDate.Parse(Day(ends)));
                if (from?.Value > to?.Value)
                    return new Rejection(place, place, "fin antérieure au début");
                return new Claim($"{id}:{table}:{row(number)}", place, $"{person.RawName}. {title}, {organization.Label}" + (from is null ? "" : $", depuis {from.Raw}") + Assemblee.Reason(entry)
                    + (to is null ? "" : $", jusqu'à {to.Raw}{Assemblee.Reason(exit)}"), kind) { Person = person, Org = organization, Title = title, Starts = from, Ends = to };
            }
        }
    }

    // La source code l'absence de commission comme une commission. Un code (« RURA ») ou un nom que plusieurs commissions ont porté n'en désigne aucune.
    internal static bool Names(string brief) => brief is not ("Aucune" or "Commission spéciale") && brief.Any(char.IsLower);

    // Le Sénat abrège ici les commissions temporaires.
    private static string Whole(string brief) => brief.Split(' ', 2) switch
    {
        ["CE", var about] => $"Commission d'enquête : {about}",
        ["CS", var about] => $"Commission spéciale : {about}",
        ["MCI", var about] => $"Mission commune d'information {about}",
        ["MI", var about] => $"Mission d'information {about}",
        _ => brief
    };

    // Les lignes après l'en-tête. Le fichier commence par la requête qui l'a produit, en commentaire.
    private static IEnumerable<(string Place, Func<string, string?> Row)> Lines(Stream content)
    {
        using var reader = new StreamReader(content, Encoding.Latin1);
        Dictionary<string, int>? header = null;
        for (var number = 1; reader.ReadLine() is { } line; number++)
        {
            if (line.Length == 0 || header is null && line[0] == '%')
                continue;
            var cells = Cells(line);
            if (header is null)
                header = cells.Select((name, i) => (name, i)).ToDictionary(c => c.name, c => c.i);
            else if (cells.Count == header.Count)
                yield return ($"ligne {number}", name => cells[header[name]].Trim() is { Length: > 0 } text ? text : null);
            else
                throw new InvalidDataException($"Ligne {number} : {cells.Count} colonnes au lieu de {header.Count}.");
        }
        if (header is null)
            throw new InvalidDataException("Le tableau du Sénat est vide.");
    }

    private static List<string> Cells(string line)
    {
        var (cells, cell, quoted) = (new List<string>(), new StringBuilder(), false);
        for (var i = 0; i < line.Length; i++)
            if (line[i] == '"' && quoted && i + 1 < line.Length && line[i + 1] == '"')
                cell.Append(line[++i]);
            else if (line[i] == '"')
                quoted = !quoted;
            else if (line[i] == ',' && !quoted)
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else
                cell.Append(line[i]);
        cells.Add(cell.ToString());
        return cells;
    }
}
