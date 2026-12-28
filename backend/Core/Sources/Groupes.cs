using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Le registre mondial des identifiants d'entités : quelle société consolide les comptes de quelle autre, d'après sa propre déclaration.
// Un fichier donne les liens, un autre les noms des trois millions d'inscrits. Seuls les liens entre sociétés, et leurs deux noms, sont conservés.
internal sealed class Groupes : Source
{
    internal const string Id = "groupes", Kind = Claim.Grouping, Updated = "déclaré_le", Direct = "lien";
    private const string Link = "lien", Company = "société", None = "";
    private static readonly string[] Companies = ["GENERAL", "FUND"];
    // Les deux registres français du commerce : leur numéro est un SIREN.
    private static readonly string[] French = ["RA000189", "RA000192"];
    private static readonly Dictionary<string, string> Kinds = new() { ["IS_DIRECTLY_CONSOLIDATED_BY"] = "direct", ["IS_ULTIMATELY_CONSOLIDATED_BY"] = "ultime" };

    private string names = "";

    internal override string Name => Id;
    internal override string License => "CC0 1.0 · GLEIF, registre mondial des identifiants d'entités juridiques (LEI)";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 1;
    internal override string Keeping => "SELECT DISTINCT n->>'value' FROM core.org_mention, jsonb_array_elements(identifiers) n WHERE n->>'authority' = 'siren'";

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        using var latest = JsonDocument.Parse(await client.GetStringAsync("https://goldencopy.gleif.org/api/v2/golden-copies/publishes/latest", token));
        var data = latest.RootElement.GetProperty("data");
        names = Address("lei2");
        return [new("liens", Address("rr"), SourceDate.Parse(Text(data, "publish_date")?[..10])?.Value, Archived: true)];

        string Address(string file) => Text(data.GetProperty(file).GetProperty("full_file").GetProperty("csv"), "url") ?? throw new InvalidDataException($"Fichier GLEIF introuvable : {file}.");
    }

    // L'extrait gardé : une ligne par lien, puis une ligne par société citée.
    internal override async Task<Stream> OpenAsync(HttpClient client, RemoteFile file, CancellationToken token)
    {
        var (kept, cited) = (new MemoryStream(), new HashSet<string>());
        await using var writer = new StreamWriter(kept, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" };
        await foreach (var row in RowsAsync(client, file.Url, token))
        {
            var (child, parent) = (row("Relationship.StartNode.NodeID"), row("Relationship.EndNode.NodeID"));
            if (!Kinds.TryGetValue(row("Relationship.RelationshipType"), out var kind) || row("Relationship.RelationshipStatus") != "ACTIVE" || child == parent)
                continue;
            // Les autres périodes sont celles d'un exercice comptable ou d'un dépôt.
            var start = Enumerable.Range(1, 5).Where(i => row($"Relationship.Period.{i}.periodType") == "RELATIONSHIP_PERIOD").Select(i => Day(row($"Relationship.Period.{i}.startDate"))).FirstOrDefault(None);
            await writer.WriteLineAsync(string.Join('\t', Link, child, parent, kind, start, Day(row("Registration.LastUpdateDate"))));
            cited.Add(child);
            cited.Add(parent);
        }
        await foreach (var row in RowsAsync(client, names, token))
            if (cited.Contains(row("LEI")))
                await writer.WriteLineAsync(string.Join('\t', Company, row("LEI"), row("Entity.LegalName").ReplaceLineEndings(" ").Replace('\t', ' ').Trim(), row("Entity.LegalAddress.Country"),
                    French.Contains(row("Entity.RegistrationAuthority.RegistrationAuthorityID")) ? Siren(row("Entity.RegistrationAuthority.RegistrationAuthorityEntityID")) : None, row("Entity.EntityCategory")));
        await writer.FlushAsync(token);
        kept.Position = 0;
        return kept;
    }

    // Les sociétés déjà connues par leur SIREN, puis toutes celles au-dessus d'elles.
    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var (companies, parents) = (new Dictionary<string, OrgMention>(), new Dictionary<string, (string Lei, string Kind, string Start, string Updated)>());
        var known = new List<string>();
        using var reader = new StreamReader(content);
        while (reader.ReadLine() is { } line)
        {
            var cells = line.Split('\t');
            if (cells is [Link, var child, var parent, var kind, var start, var updated])
            {
                // La mère directe passe avant la tête du groupe.
                if (kind == "direct" || !parents.ContainsKey(child))
                    parents[child] = (parent, kind, start, updated);
            }
            // Une commune ou un entrepreneur individuel n'est pas une société : le registre place des villes sous la Présidence de la République.
            else if (cells is [Company, var lei, { Length: > 0 } name, var country, var siren, var category] && Companies.Contains(category))
            {
                companies[lei] = new(lei, $"{Company} {lei}", $"{name} ({country}), LEI {lei}{(siren.Length > 0 ? $", SIREN {siren}" : "")}", name)
                {
                    // Le SIREN suffit à retrouver une société française. Un seul numéro : le premier dans l'ordre alphabétique sert de clé.
                    Identifiers = [siren.Length > 0 ? new("siren", siren) : new("lei", lei)], Attributes = Attributes(("pays", country), ("page", Page(lei)))
                };
                if (edition.Kept.Contains(siren))
                    known.Add(lei);
            }
        }
        var (written, linked) = (new HashSet<string>(), new HashSet<string>());
        foreach (var first in known)
            for (var lei = first; linked.Add(lei) && parents.TryGetValue(lei, out var up) && companies.TryGetValue(up.Lei, out var parent); lei = up.Lei)
            {
                var child = companies[lei];
                foreach (var mention in new[] { child, parent }.Where(m => written.Add(m.Key)))
                    yield return mention;
                yield return new Claim(lei, $"{Link} {lei} {up.Lei}", $"{child.Label} : comptes consolidés par {parent.Label}{(up.Start.Length > 0 ? $", depuis le {up.Start}" : "")}. Déclaration du {up.Updated}.", Kind)
                {
                    Org = child, OtherOrg = parent, Starts = SourceDate.Parse(up.Start), Attributes = Attributes((Direct, up.Kind), (Updated, up.Updated), ("page", Page(lei)))
                };
            }
    }

    private static string Page(string lei) => $"https://search.gleif.org/#/record/{lei}";

    private static string Day(string moment) => moment.Length >= 10 ? moment[..10] : None;

    private static string Siren(string number) => string.Concat(number.Where(char.IsAsciiDigit)) is { Length: 9 } siren ? siren : None;

    // Une archive de 500 Mo se lit par morceaux, depuis un fichier effacé aussitôt.
    private static async IAsyncEnumerable<Func<string, string>> RowsAsync(HttpClient client, string url, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 17, FileOptions.DeleteOnClose);
        await using (var source = await client.GetStreamAsync(url, token))
            await source.CopyToAsync(file, token);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        using var reader = new StreamReader(archive.Entries.Single().Open());
        var columns = Cells(reader)?.Select((name, i) => (name, i)).ToDictionary(c => c.name, c => c.i) ?? throw new InvalidDataException($"Fichier GLEIF vide : {url}.");
        while (Cells(reader) is { } cells)
            yield return name => columns.TryGetValue(name, out var at) && at < cells.Count ? cells[at] : None;
    }

    // Une ligne du fichier CSV : une cellule entre guillemets peut contenir une virgule, un guillemet doublé ou un retour à la ligne.
    private static List<string>? Cells(TextReader reader)
    {
        if (reader.Peek() < 0)
            return null;
        var (cells, cell, quoted) = (new List<string>(), new StringBuilder(), false);
        for (var next = reader.Read(); next >= 0 && (quoted || next != '\n'); next = reader.Read())
        {
            if (next == '"' && quoted && reader.Peek() == '"')
                cell.Append((char)reader.Read());
            else if (next == '"')
                quoted = !quoted;
            else if (next == ',' && !quoted)
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else if (quoted || next != '\r')
                cell.Append((char)next);
        }
        cells.Add(cell.ToString());
        return cells;
    }
}
