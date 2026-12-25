using System.Text;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les communes de France : le Code officiel géographique de l'Insee et la table des SIREN de la DGCL (BANATIC).
// Elles ne deviennent pas des fiches : elles identifient les communes que d'autres sources citent.
internal sealed class Communes : Source
{
    internal override string Name => "communes";
    internal override string License => "Licence ouverte 2.0";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) => Task.FromResult<IReadOnlyList<RemoteFile>>(
    [
        new("cog", "https://www.insee.fr/fr/statistiques/fichier/8740222/v_commune_2026.csv", new(2026, 1, 1), Archived: true),
        new("dgcl", "https://static.data.gouv.fr/resources/base-nationale-sur-les-intercommunalites/20250312-083024/correspondance-code-commune-siren.csv", new(2025, 3, 12), Archived: true)
    ]);

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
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
            yield return new OrgMention($"{edition.ExternalId}:{code}", $"ligne {number}", line, name)
            {
                Kind = "commune",
                Identifiers = official ? [new("insee:COMM", code)] : [new("insee:COMM", code), new("siren", cells[1])],
                Attributes = Attributes((Organizations.Asked, OrgNames.Read($"Commune {name}").Key), ("departement", Department(code)), ("region", official ? cells[2] : null))
            };
        }
    }

    internal static string Department(string code) => code[..(code.StartsWith("97", StringComparison.Ordinal) || code.StartsWith("98", StringComparison.Ordinal) ? 3 : 2)];
}
