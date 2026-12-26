using System.Text;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Sénateurs actuels et anciens, mandats parlementaires, commissions, bureau et fonctions ministérielles.
// L'export est un script PostgreSQL : seules ses lignes de données (COPY) sont lues, rien n'est exécuté.
internal sealed class Senat : Source
{
    private static readonly HashSet<string> Tables =
        ["sen", "elusen", "eludep", "elueur", "minind", "com", "typorg", "memcom", "foncom", "fonmemcom", "bur", "senbur", "dpt"];
    // Pourquoi un mandat commence ou finit. L'export peut ne pas les contenir.
    private static readonly HashSet<string> Reasons = ["etadebman", "etafinman"];

    internal override string Name => "senat";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override int ReaderVersion => 5;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("export_sens", "https://data.senat.fr/data/senateurs/export_sens.zip")]);

    // La licence demande la date de mise à jour : celle du fichier dans l'archive.
    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var tables = Tables.Concat(Reasons).ToDictionary(t => t, _ => new List<Line>());
        foreach (var line in Lines(content, Tables, Reasons))
            tables[line.Table].Add(line);
        var people = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var row in tables["sen"])
        {
            if (row["senmat"] is not { } id || row["senprenomuse"] is not { } given || row["sennomuse"] is not { } family)
            {
                yield return new Rejection(row.Locator, row.Locator, "sénateur sans matricule ou sans nom");
                continue;
            }
            var page = row["sendaiurl"]?.Split("/pages_nominatives/") is [_, var slug] ? slug.Replace(".html", "").Trim('/') : null;
            var person = new PersonMention(id, row.Locator, $"{row["quacod"]} {given} {family}, matricule {id}".Trim(), $"{given} {family}", given, family)
            {
                Civility = row["quacod"], Birth = row["sendatnai"]?.Split(' ')[0],
                Identifiers = [new("senat", id), .. string.IsNullOrEmpty(page) ? (Identifier[])[] : [new("hatvp:page", page)]],
                Attributes = Attributes(("profession", row["sendespro"]),
                    ("page", Page(family, given, id)))
            };
            people.Add(id, person);
            yield return person;
        }

        var senate = new OrgMention("senat", $"{tables["elusen"][0].Locator}", "Sénat", "Sénat") { Kind = "assemblée", Identifiers = [Dila.Senate] };
        var assembly = new OrgMention("assemblee-nationale", $"{tables["eludep"][0].Locator}", "Assemblée nationale", "Assemblée nationale") { Kind = "assemblée", Identifiers = [Dila.Assembly] };
        var europe = new OrgMention("parlement-europeen", $"{tables["elueur"][0].Locator}", "Parlement européen", "Parlement européen") { Kind = "assemblée" };
        var bureau = new OrgMention("senat:bureau", $"{tables["bur"][0].Locator}", "Bureau du Sénat", "Bureau du Sénat") { Kind = "organe parlementaire" };
        foreach (var institution in new[] { senate, assembly, europe, bureau })
            yield return institution;

        var types = Index(tables["typorg"], "typorgcod");
        var committees = new Dictionary<string, OrgMention>(StringComparer.Ordinal);
        foreach (var row in tables["com"])
        {
            // La source code l'absence de commission comme une commission.
            if ((row["evelil"] ?? row["evelib"]) == "Aucune")
                continue;
            var type = row["typorgcod"] is { } code && types.TryGetValue(code, out var found) ? found["typorglib"] : null;
            if (row["orgcod"] is not { } id || (row["comlilmin"] ?? row["evelil"] ?? row["evelib"] ?? row["evelic"]) is not { } label)
            {
                yield return new Rejection(row.Locator, row.Locator, "commission sans code ou sans nom");
                continue;
            }
            // Une commission mixte paritaire ne porte que le titre du texte examiné.
            if (row["typorgcod"] == "CMP")
                label = $"Commission mixte paritaire : {label}";
            var committee = new OrgMention($"commission:{id}", row.Locator, label, label)
            {
                // Les tableaux du Sénat (SenatTableaux) ne donnent que son nom court.
                Kind = "organe parlementaire", Identifiers = [new("senat:organe", id), .. row["typorgcod"] != "CMP" && row["comlibameli"] is { } brief && SenatTableaux.Names(brief) ? (Identifier[])[new("senat:organe", brief)] : []], Attributes = Attributes(("type", type))
            };
            committees.Add(id, committee);
            yield return committee;
        }

        var departments = Index(tables["dpt"], "dptnum");
        var (entries, exits) = (Index(tables["etadebman"], "etadebmancod"), Index(tables["etafinman"], "etafinmancod"));
        foreach (var row in tables["elusen"])
            yield return Fact(row, "eluid", "mandat", senate, "Sénateur", "elu",
                row["dptnum"] is { } number && departments.TryGetValue(number, out var department) ? department["dptlib"] : null, null,
                // Le commentaire dit qui est remplacé, et pourquoi.
                row["evelil"] ?? Cause(entries, row["etadebmancod"], "etadebmanlic"), Cause(exits, row["etafinmancod"], "etafinmanlic"));
        foreach (var row in tables["eludep"])
            yield return Fact(row, "eluid", "mandat", assembly, "Député", "elu");
        foreach (var row in tables["elueur"])
            yield return Fact(row, "eluid", "mandat", europe, "Député européen", "elu");
        foreach (var row in tables["minind"])
            yield return row["evelil"] is { } title ? Fact(row, "minid", "fonction gouvernementale", null, title, "min")
                : new Rejection(row.Locator, row.Locator, "fonction ministérielle sans intitulé");

        var bureauRoles = Index(tables["bur"], "burcod");
        foreach (var row in tables["senbur"])
            yield return row["burcod"] is "AUCUNSEN" or null ? new Rejection(row.Locator, row.Locator, "aucune fonction au bureau")
                : Fact(row, "senburid", "fonction parlementaire", bureau, bureauRoles[row["burcod"]!]["burlib"], "senbur");

        var memberships = Index(tables["memcom"], "memcomid");
        foreach (var row in tables["memcom"])
            yield return Committee(row) is { } committee
                ? Fact(row, "memcomid", "fonction parlementaire", committee,
                    row["memcomtitsup"] switch { "TITULAIRE" => "Membre titulaire", "SUPPLEANT" => "Membre suppléant", _ => "Membre" }, "memcom")
                : new Rejection(row.Locator, row.Locator, "sans commission");
        var committeeRoles = Index(tables["foncom"], "foncomcod");
        foreach (var row in tables["fonmemcom"])
            if (row["foncomcod"] is "MEMBRECOM" or null)
                yield return new Rejection(row.Locator, row.Locator, "simple membre, déjà donné par l'appartenance à la commission");
            else if (row["memcomid"] is { } id && memberships.TryGetValue(id, out var membership) && Committee(membership) is { } committee)
                yield return Fact(row, "fonmemcomid", "fonction parlementaire", committee, committeeRoles[row["foncomcod"]!]["foncomlib"],
                    "fonmemcom", null, membership["senmat"]);
            else
                yield return new Rejection(row.Locator, row.Locator, "fonction dans une commission inconnue");

        OrgMention? Committee(Line row) => row["orgcod"] is { } id ? committees.GetValueOrDefault(id) : null;

        // Les colonnes de dates portent toutes le même suffixe après le nom de la table.
        Row Fact(Line row, string idColumn, string kind, OrgMention? organization, string? title, string prefix, string? seat = null, string? senator = null, string? entry = null, string? exit = null)
        {
            if ((senator ?? row["senmat"]) is not { } id || !people.TryGetValue(id, out var person))
                return new Rejection(row.Locator, row.Locator, "sénateur absent du fichier");
            var (starts, ends) = (Date(row, prefix + "datdeb", prefix + "anndeb"), Date(row, prefix + "datfin", prefix + "annfin"));
            if (starts?.Value > ends?.Value && starts?.Precision == "day" && ends?.Precision == "day")
                return new Rejection(row.Locator, row.Locator, "fin antérieure au début");
            return new Claim($"{id}:{row.Table}:{row[idColumn]}", row.Locator,
                $"{person.RawName}. {string.Join(", ", new[] { title, organization?.Label, seat }.OfType<string>())}"
                + (starts is null ? "" : $", depuis {starts.Raw}") + Assemblee.Reason(entry) + (ends is null ? "" : $", jusqu'à {ends.Raw}{Assemblee.Reason(exit)}"), kind)
            {
                Person = person, Org = organization, Title = title, Starts = starts, Ends = ends,
                Attributes = Attributes(("circonscription", seat))
            };
        }
    }

    private static string? Cause(Dictionary<string, Line> causes, string? code, string column) => code is not null && causes.TryGetValue(code, out var cause) ? cause[column] : null;

    // L'adresse des pages du Sénat : sans accents, les mots séparés par « _ ».
    internal static string Page(string family, string given, string id) => $"https://www.senat.fr/senateur/{Slug(family)}_{Slug(given)}{id.ToLowerInvariant()}.html";
    private static string Slug(string name) => Build.Names.Letters(name).Replace(' ', '_');

    // La date entière si elle existe, sinon l'année seule.
    private static SourceDate? Date(Line row, string day, string year) => SourceDate.Parse(row[day]?.Split(' ')[0] ?? row[year]);

    private static Dictionary<string, Line> Index(List<Line> rows, string column) =>
        rows.Where(r => r[column] is not null).ToDictionary(r => r[column]!, StringComparer.Ordinal);

    // Les lignes de ces tables, dans l'ordre du fichier.
    internal static IEnumerable<Line> Lines(Stream content, HashSet<string> wanted, HashSet<string>? optional = null)
    {
        using var zip = OpenZip(content);
        var entry = zip.Entries.Single();
        // Le fichier annonce son encodage dans ses premières lignes.
        Encoding encoding = new UTF8Encoding(false, true);
        using (var head = new StreamReader(entry.Open(), Encoding.Latin1))
            for (var i = 0; i < 40 && head.ReadLine() is { } line; i++)
                if (line == "SET client_encoding = 'LATIN1';")
                    encoding = Encoding.Latin1;
        using var reader = new StreamReader(entry.Open(), encoding);
        var seen = new HashSet<string>();
        (string Name, Dictionary<string, int> Columns)? current = null;
        for (var number = 1; reader.ReadLine() is { } line; number++)
            if (current is null && line.StartsWith("COPY ", StringComparison.Ordinal) && line.EndsWith(" FROM stdin;", StringComparison.Ordinal))
            {
                var (open, close) = (line.IndexOf('('), line.LastIndexOf(')'));
                current = (line[5..open].Trim(), line[(open + 1)..close].Replace("\"", "").Split(", ").Select((name, i) => (name, i)).ToDictionary(c => c.name, c => c.i));
            }
            else if (line == @"\.")
                current = null;
            else if (current is { } table && (wanted.Contains(table.Name) || optional?.Contains(table.Name) == true) && line.Length > 0)
            {
                seen.Add(table.Name);
                yield return new(table.Name, $"{entry.Name}#L{number}", table.Columns, line.Split('\t'));
            }
        // Un fichier tronqué laisse un bloc ouvert ou une table absente.
        if (current is not null || !wanted.IsSubsetOf(seen))
            throw new InvalidDataException("L'export du Sénat est incomplet.");
    }

    internal sealed record Line(string Table, string Locator, Dictionary<string, int> Columns, string[] Fields)
    {
        internal string? this[string column] => Columns.TryGetValue(column, out var index) && Fields[index] is var field && field != @"\N"
            && field.Replace(@"\r", " ").Replace(@"\n", " ").Replace(@"\t", " ").Replace(@"\\", @"\").Trim() is { Length: > 0 } text ? text : null;
    }
}
