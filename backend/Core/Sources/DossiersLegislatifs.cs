using System.Text.Json;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les textes de loi, de leur dépôt à leur promulgation. Le fichier de l'Assemblée suit chaque texte dans les deux chambres.
// Un dossier est une activité, chacune de ses étapes en est une autre, rattachée au dossier.
internal sealed class DossiersLegislatifs : Source
{
    internal const string Id = "assemblee-dossiers";
    internal const string Kind = "dossier législatif";
    internal const string Step = "étape";
    internal const string Sponsor = "initiateur";
    internal const string Rapporteur = "rapporteur";
    // Sous cette clé, un scrutin garde le numéro de son dossier : celui de l'Assemblée, ou celui du Sénat.
    internal const string Key = "dossier";
    internal const string Senate = "sénat";

    internal override string Name => Id;
    internal override string License => "Licence ouverte · Assemblée nationale";
    internal override int ReaderVersion => 1;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        const string folder = "https://data.assemblee-nationale.fr/static/openData/repository/";
        return Task.FromResult<IReadOnlyList<RemoteFile>>(
        [
            new("15", folder + "15/loi/dossiers_legislatifs/Dossiers_Legislatifs_XV.json.zip", Archived: true),
            new("16", folder + "16/loi/dossiers_legislatifs/Dossiers_Legislatifs.json.zip", Archived: true), new("17", folder + "17/loi/dossiers_legislatifs/Dossiers_Legislatifs.json.zip")
        ]);
    }

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        var people = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            if (Assemblee.Child(json.RootElement, "dossierParlementaire") is { } folder)
                foreach (var row in ReadFolder(folder, entry.FullName, people))
                    yield return row;
        }
    }

    private static IEnumerable<Row> ReadFolder(JsonElement folder, string file, Dictionary<string, PersonMention> people)
    {
        var place = $"{file}#/dossierParlementaire";
        if (Text(folder, "uid") is not { } id || Assemblee.Child(folder, "titreDossier") is not { } titles || Text(titles, "titre") is not { } title)
        {
            yield return new Rejection(file, file, "dossier sans numéro ou sans titre");
            yield break;
        }
        if ((Text(folder, "@xsi:type") ?? "DossierLegislatif_Type") != "DossierLegislatif_Type")
        {
            yield return new Rejection(id, place, "dossier qui n'est pas un texte de loi");
            yield break;
        }
        var steps = Steps(Assemblee.Child(folder, "actesLegislatifs", "acteLegislatif"), $"{place}/actesLegislatifs/acteLegislatif", null).ToArray();
        var law = steps.Select(s => s.Act).LastOrDefault(a => Text(a, "@xsi:type") == "Promulgation_Type");
        var journal = Assemblee.Child(law, "infoJO") ?? default;
        var dossier = new Activity(id, place, title, Kind, title)
        {
            Starts = steps.Select(s => SourceDate.Parse(Text(s.Act, "dateActe"))).Where(d => d?.Value is not null).MinBy(d => d!.Value),
            Ends = SourceDate.Parse(Text(law, "dateActe")), Status = law.ValueKind == JsonValueKind.Undefined ? null : "promulgué",
            // La liste des étapes fait partie du dossier : une étape de plus remplace le dossier et toutes ses étapes.
            Details = Attributes(("page", $"https://www.assemblee-nationale.fr/dyn/{Text(folder, "legislature")}/dossiers/{id}"),
                ("procédure", Text(Assemblee.Child(folder, "procedureParlementaire") ?? default, "libelle")), (Senate, Text(titles, "senatChemin")?.Split('/')[^1].Split('.')[0]),
                ("loi", Text(law, "codeLoi")), ("titre_loi", Text(law, "titreLoi")), ("journal", Text(journal, "dateJO")), ("page_loi", Text(journal, "urlLegifrance")),
                ("étapes", $"{Ids.From(string.Join('\n', steps.Select(s => s.Act.GetRawText()))):N}"))
        };
        yield return dossier;
        foreach (var (sponsor, at) in Assemblee.Each(Assemblee.Child(folder, "initiateur", "acteurs", "acteur"), $"{place}/initiateur/acteurs/acteur").DistinctBy(s => Text(s.Item, "acteurRef")))
            if (Text(sponsor, "acteurRef") is { } actor)
                foreach (var row in Takes(dossier, actor, Sponsor, Sponsor, at, people))
                    yield return row;

        foreach (var (rank, (act, at, stage)) in steps.Index())
        {
            // Les textes déposés et adoptés à cette étape : les amendements portent sur eux.
            var texts = new[] { Text(act, "texteAssocie"), Text(act, "texteAdopte") }
                .Concat(Assemblee.Each(Assemblee.Child(act, "textesAssocies", "texteAssocie"), "").Select(t => Text(t.Item, "refTexteAssocie"))).OfType<string>().Distinct();
            var ballots = Assemblee.Each(Assemblee.Child(act, "voteRefs", "voteRef"), "").Select(v => v.Item.ToString());
            var code = Text(act, "codeActe") ?? "";
            var label = Text(Assemblee.Child(act, "libelleActe") ?? default, "nomCanonique")?.TrimEnd('.') ?? code;
            var step = new Activity(Text(act, "uid")!, at, $"{stage}. {label}", Step, label)
            {
                Parent = dossier, Starts = SourceDate.Parse(Text(act, "dateActe")),
                Status = new[] { "statutConclusion", "decision" }.Select(name => Text(Assemblee.Child(act, name) ?? default, "libelle")).OfType<string>().FirstOrDefault(),
                Details = Attributes(("rang", $"{rank}"), ("stade", stage), ("chambre", code.Split('-') switch
                {
                    [.., "AN"] or ["CMP", _, "AN", ..] => "Assemblée nationale", [.., "SN"] or ["CMP", _, "SN", ..] => "Sénat",
                    _ => code.StartsWith("AN", StringComparison.Ordinal) ? "Assemblée nationale" : code.StartsWith("SN", StringComparison.Ordinal) ? "Sénat" : null
                }), ("organe", Text(act, "organeRef")), ("textes", string.Join(' ', texts)), ("scrutins", string.Join(' ', ballots)), ("page", Text(act, "urlConclusion")))
            };
            yield return step;
            foreach (var (named, where) in Assemblee.Each(Assemblee.Child(act, "rapporteurs", "rapporteur"), $"{at}/rapporteurs/rapporteur").DistinctBy(r => Text(r.Item, "acteurRef")))
                if (Text(named, "acteurRef") is { } actor)
                    foreach (var row in Takes(step, actor, Rapporteur, Text(named, "typeRapporteur") ?? Rapporteur, where, people))
                        yield return row;
        }
    }

    // Les actes datés ou qui nomment un rapporteur, dans l'ordre du fichier. Les réunions et les séances n'en font pas partie.
    private static IEnumerable<(JsonElement Act, string Locator, string Stage)> Steps(JsonElement? acts, string locator, string? stage)
    {
        foreach (var (act, at) in Assemblee.Each(acts, locator))
        {
            var titles = Assemblee.Child(act, "libelleActe") ?? default;
            var name = stage ?? Text(titles, "libelleCourt") ?? Text(titles, "nomCanonique") ?? "";
            if (Text(act, "uid") is not null && (Text(act, "dateActe") is not null || Assemblee.Child(act, "rapporteurs") is { ValueKind: JsonValueKind.Object })
                && Text(act, "@xsi:type") is not ("DiscussionCommission_Type" or "DiscussionSeancePublique_Type" or "CreationOrganeTemporaire_Type"))
                yield return (act, at, name);
            foreach (var step in Steps(Assemblee.Child(act, "actesLegislatifs", "acteLegislatif"), $"{at}/actesLegislatifs/acteLegislatif", name))
                yield return step;
        }
    }

    // Le fichier ne donne pas les noms : chacun est une mention sans nom, reliée par son identifiant officiel.
    private static IEnumerable<Row> Takes(Activity activity, string actor, string role, string value, string locator, Dictionary<string, PersonMention> people)
    {
        if (!people.TryGetValue(actor, out var person))
        {
            people.Add(actor, person = new(actor, locator, actor, "", "", "") { Identifiers = [new("assemblee", actor)] });
            yield return person;
        }
        yield return new Participation($"{activity.Key}:{role}:{actor}", locator, value, activity, role) { Person = person, Value = value };
    }
}
