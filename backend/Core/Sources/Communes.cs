using System.Text;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les communes de France : le Code officiel géographique de l'Insee et la table des SIREN de la DGCL (BANATIC).
// Elles ne deviennent pas des fiches : elles identifient les communes que d'autres sources citent.
// Les intercommunalités et les communes nées d'une fusion ont, elles, une histoire à montrer : elles ont une fiche.
internal sealed class Communes : Source
{
    internal override string Name => "communes";
    internal override string License => "Licence ouverte 2.0";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override int ReaderVersion => 2;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>(
    [
        new("cog", "https://www.insee.fr/fr/statistiques/fichier/8740222/v_commune_2026.csv", new(2026, 1, 1), Archived: true),
        new("dgcl", "https://static.data.gouv.fr/resources/base-nationale-sur-les-intercommunalites/20250312-083024/correspondance-code-commune-siren.csv", new(2025, 3, 12), Archived: true),
        new("mouvements", "https://www.insee.fr/fr/statistiques/fichier/8740222/v_mvt_commune_2026.csv", new(2026, 1, 1), Archived: true),
        new("perimetres", "https://static.data.gouv.fr/resources/base-nationale-sur-les-intercommunalites/20250203-144053/perimetre-epci-a-fp.csv", new(2025, 2, 3), Archived: true)
    ]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition) => edition.ExternalId switch
    {
        "mouvements" => ReadMergers(content),
        "perimetres" => ReadPerimeters(content),
        _ => ReadTowns(content, edition)
    };

    // Les fusions : fusion simple, commune nouvelle, fusion-association. Une commune rétablie depuis n'est plus remplacée.
    private static IEnumerable<Row> ReadMergers(Stream content)
    {
        using var reader = new StreamReader(content);
        reader.ReadLine();
        var lines = new List<(int Number, string Line, string[] Cells)>();
        for (var number = 2; reader.ReadLine() is { } line; number++)
            lines.Add((number, line, [.. line.Split(',').Select(c => c.Trim('"'))]));
        var restored = lines.Where(l => l.Cells[0] == "21").ToLookup(l => l.Cells[9], l => l.Cells[1]);
        foreach (var (number, line, c) in lines)
        {
            if (c[0] is not ("31" or "32" or "33") || c[2] != "COM" || c[8] != "COM" || restored[c[3]].Any(date => string.CompareOrdinal(date, c[1]) > 0))
                continue;
            // Le chef-lieu garde son nom et son numéro : c'est la même fiche.
            if (c[3] == c[9] && c[7] == c[13])
                continue;
            // La commune née de la fusion reprend souvent le numéro d'une ancienne : celle-ci garde sa fiche sous un numéro à elle.
            var before = Town(c[3], c[4], c[6], c[3] == c[9] ? new("insee:commune-avant-fusion", $"{c[3]}/{c[1]}") : new("insee:COMM", c[3]));
            var after = Town(c[9], c[10], c[12], new("insee:COMM", c[9]));
            yield return before;
            yield return after;
            yield return new Claim($"fusion:{c[1]}:{c[3]}:{c[9]}", $"ligne {number}", $"{c[7]} ({c[3]}) remplacée par {c[13]} ({c[9]}) le {c[1]}", "succession") { Org = after, OtherOrg = before, Starts = SourceDate.Parse(c[1]) };

            OrgMention Town(string code, string article, string name, Identifier identifier) =>
                new($"fusion:{identifier.Value}", $"ligne {number}", line, $"Commune {Articles.GetValueOrDefault(article, "de ")}{name} ({Department(code)})") { Kind = "commune", Identifiers = [identifier] };
        }
    }

    // L'article du nom, tel que l'Insee le code : « du Havre », « de La Rochelle ».
    private static readonly Dictionary<string, string> Articles = new() { ["1"] = "d'", ["2"] = "du ", ["3"] = "de La ", ["4"] = "des ", ["5"] = "de L'", ["6"] = "des ", ["7"] = "de Las ", ["8"] = "de Los " };

    private static IEnumerable<Row> ReadPerimeters(Stream content)
    {
        using var reader = new StreamReader(content, Encoding.Latin1);
        reader.ReadLine();
        for (var number = 2; reader.ReadLine() is { } line; number++)
        {
            var c = line.Split(';');
            if (c is not [_, _, { Length: > 0 }, ..] || c.Length < 12)
            {
                yield return new Rejection($"ligne {number}", $"ligne {number}", "intercommunalité sans nom");
                continue;
            }
            var name = Natures.FirstOrDefault(n => c[2].StartsWith(n.Key + " ", StringComparison.Ordinal)) is { Key: { } sign, Value: var full } ? full + c[2][sign.Length..] : c[2];
            var group = new OrgMention($"epci:{c[1]}", $"ligne {number}", $"{c[2]}, {c[3]}, SIREN {c[1]}", name) { Kind = "intercommunalité", Identifiers = [new("siren", c[1])] };
            var town = Answer("dgcl", c[9], c[11], [new("insee:COMM", c[9]), new("siren", c[10])], null, $"ligne {number}", line);
            yield return group;
            yield return town;
            yield return new Claim($"epci:{c[1]}:{c[9]}", $"ligne {number}", $"{c[11]} ({c[9]}), membre de {c[2]}", "rattachement") { Org = town, OtherOrg = group };
        }
    }

    private static readonly Dictionary<string, string> Natures = new() { ["CC"] = "Communauté de communes", ["CA"] = "Communauté d'agglomération", ["CU"] = "Communauté urbaine" };

    private static OrgMention Answer(string file, string code, string name, Identifier[] identifiers, string? region, string locator, string line) => new($"{file}:{code}", locator, line, name)
    {
        Kind = "commune",
        Identifiers = identifiers,
        Attributes = Attributes((Organizations.Asked, OrgNames.Read($"Commune {name}").Key), ("departement", Department(code)), ("region", region))
    };

    private static IEnumerable<Row> ReadTowns(Stream content, Edition edition)
    {
        var official = edition.ExternalId == "cog";
        using var reader = new StreamReader(content, official ? Encoding.UTF8 : Encoding.Latin1);
        reader.ReadLine();
        for (var number = 2; reader.ReadLine() is { } line; number++)
        {
            var cells = line.Split(official ? ',' : ';').Select(c => c.Trim('"')).ToArray();
            // « COM » : une commune d'aujourd'hui, ni déléguée ni associée.
            if (official && cells[0] != "COM")
                continue;
            var (code, name) = official ? (cells[1], cells[9]) : (cells[0], cells[2]);
            yield return Answer(edition.ExternalId, code, name, official ? [new("insee:COMM", code)] : [new("insee:COMM", code), new("siren", cells[1])], official ? cells[2] : null, $"ligne {number}", line);
        }
    }

    internal static string Department(string code) => code[..(code.StartsWith("97", StringComparison.Ordinal) || code.StartsWith("98", StringComparison.Ordinal) ? 3 : 2)];
}
