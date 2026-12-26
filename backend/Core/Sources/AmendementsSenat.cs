using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les amendements du Sénat depuis 2001, dans la base AMELI, avec les mêmes types que ceux de l'Assemblée.
// Un amendement rectifié change d'identifiant mais garde son numéro : seule sa dernière version est lue.
internal sealed class AmendementsSenat : Source
{
    private const string Nobody = "0";
    private static readonly HashSet<string> Tables = ["amd", "amdsen", "sen_ameli", "ses", "sor", "sub", "txt_ameli"];

    internal override string Name => "senat-amendements";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 2;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>([new("ameli", "https://data.senat.fr/data/ameli/ameli.zip")]);

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    private sealed record Filed(string Id, string Text, string Number, int Revision, string? On, string Depositor, string? Outcome, string? Place, bool Refused, string? Parent, string Locator);
    private readonly record struct Signature(string Senator, int Rank, string Locator);

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var filed = new Dictionary<(string Text, string Number), Filed>();
        // Le numéro d'un amendement, à partir de l'identifiant de chacune de ses versions.
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var signatures = new Dictionary<string, List<Signature>>(StringComparer.Ordinal);
        var senators = new Dictionary<string, (string Matricule, string Locator)>(StringComparer.Ordinal);
        var (years, outcomes, places) = (new Dictionary<string, int>(), new Dictionary<string, string?>(), new Dictionary<string, string?>());
        var texts = new Dictionary<string, (Activity Bill, string Folder)>(StringComparer.Ordinal);
        // Les amendements précèdent leurs signatures et tous les libellés dans le fichier.
        foreach (var row in Senat.Lines(content, Tables))
            switch (row.Table)
            {
                case "amd" when row["typ"] is not ("A" or "S"):
                    yield return new Rejection(row["id"]!, row.Locator, "motion de procédure");
                    break;
                case "amd" when row["txtid"] is null || row["num"] is null:
                    yield return new Rejection(row["id"]!, row.Locator, "amendement sans texte ou sans numéro");
                    break;
                case "amd":
                    var (key, revision) = ((row["txtid"]!, row["num"]!), int.Parse(row["rev"]!));
                    if (!filed.TryGetValue(key, out var known) || known.Revision < revision)
                        filed[key] = new(row["id"]!, key.Item1, key.Item2, revision, row["datdep"]?.Split(' ')[0], row["nomentid"] ?? Nobody, row["sorid"], row["subid"], row["irrid"] is not null, row["amdperid"], row.Locator);
                    keys.Add(row["id"]!, $"senat-{key.Item1}-{key.Item2}");
                    break;
                case "amdsen":
                    if (!signatures.TryGetValue(row["amdid"]!, out var signed))
                        signatures.Add(row["amdid"]!, signed = []);
                    signed.Add(new(string.Intern(row["senid"]!), int.Parse(row["rng"]!), row.Locator));
                    break;
                case "sen_ameli" when row["mat"] is { } matricule:
                    senators.Add(row["entid"]!, (matricule, row.Locator));
                    break;
                case "ses":
                    years.Add(row["id"]!, int.Parse(row["ann"]!));
                    break;
                case "sor":
                    outcomes.Add(row["id"]!, row["lib"]);
                    break;
                case "sub":
                    places.Add(row["id"]!, row["lib"]);
                    break;
                case "txt_ameli" when row["int"] is { } title && row["numabs"] is { } number && years.TryGetValue(row["sesdepid"] ?? "", out var year):
                    var bill = new Activity($"senat-{row["id"]}", row.Locator, title, AmendementsAssemblee.Bill, title)
                    {
                        Starts = SourceDate.Parse(row["datdep"]?.Split(' ')[0]),
                        Details = Attributes(("numéro", number), ("page", row["doslegsignet"] is { } folder ? $"https://www.senat.fr/dossier-legislatif/{folder}.html" : null))
                    };
                    texts.Add(row["id"]!, (bill, $"{(row["txttyp"] == "C" ? "commissions/" : "")}{year}-{year + 1}/{number}"));
                    yield return bill;
                    break;
            }

        var signers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var amendment in filed.Values)
        {
            var id = $"senat-{amendment.Text}-{amendment.Number}";
            if (!texts.TryGetValue(amendment.Text, out var text))
            {
                yield return new Rejection(id, amendment.Locator, "amendement d'un texte absent du fichier");
                continue;
            }
            var place = places.GetValueOrDefault(amendment.Place ?? "");
            var title = $"Amendement n° {amendment.Number}{(amendment.Revision > 0 ? " rectifié" : "")}";
            // Le premier signataire est l'auteur. Sans liste, le déposant l'est s'il est sénateur : le Gouvernement, un groupe ou une commission ne sont pas des personnes.
            // Le Sénat efface lui-même l'auteur d'un amendement retiré avant la séance.
            var signed = (signatures.GetValueOrDefault(amendment.Id) ?? [new(amendment.Depositor, 0, amendment.Locator)]).Where(s => senators.ContainsKey(s.Senator)).OrderBy(s => s.Rank)
                .Select(s => (Signature: s, Senator: senators[s.Senator], Role: s.Rank == 0 ? AmendementsAssemblee.Author : AmendementsAssemblee.Cosigner)).ToArray();
            var activity = new Activity(id, amendment.Locator, $"{title}{(place is null ? "" : $", {place}")}", AmendementsAssemblee.Kind, title)
            {
                Starts = SourceDate.Parse(amendment.On),
                Status = amendment.Depositor == Nobody ? "Retiré avant la séance" : outcomes.GetValueOrDefault(amendment.Outcome ?? "") ?? (amendment.Refused ? "Irrecevable" : null),
                Details = Attributes((AmendementsAssemblee.BillKey, text.Bill.Key), (AmendementsAssemblee.ParentKey, keys.GetValueOrDefault(amendment.Parent ?? "")), ("article", place), (AmendementsAssemblee.Signed, AmendementsAssemblee.Digest(signed.Select(s => (s.Senator.Matricule, s.Role)))),
                    ("page", $"https://www.senat.fr/amendements/{text.Folder}/Amdt_{amendment.Number}.html"))
            };
            yield return activity;
            foreach (var (signature, senator, role) in signed)
            {
                if (!signers.TryGetValue(senator.Matricule, out var person))
                {
                    signers.Add(senator.Matricule, person = new(senator.Matricule, senator.Locator, senator.Matricule, "", "", "") { Identifiers = [new("senat", senator.Matricule)] });
                    yield return person;
                }
                yield return new Participation($"{id}:{senator.Matricule}", signature.Locator, role, activity, role) { Person = person };
            }
        }
    }
}
