using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les amendements de la législature, avec leur auteur et leurs cosignataires, et les textes qu'ils modifient.
// Les fichiers ne donnent pas les noms : un signataire est une mention sans nom, reliée par son identifiant officiel.
internal sealed partial class AmendementsAssemblee : Source
{
    internal const string Id = "assemblee-amendements";
    internal const string Kind = "amendement";
    internal const string Bill = "texte";
    internal const string Author = "auteur";
    internal const string Cosigner = "cosignataire";
    // Sous cette clé, l'amendement garde le numéro officiel du texte qu'il modifie.
    internal const string BillKey = "texte";
    internal const string Signed = "signataires";
    // Un sous-amendement garde le numéro officiel de l'amendement qu'il modifie.
    internal const string ParentKey = "amendement";
    // Le jour où l'assemblée a statué.
    internal const string Decided = "décidé_le";

    private const string Site = "https://www.assemblee-nationale.fr/dyn/";

    internal override string Name => Id;
    internal override string License => "Licence ouverte · Assemblée nationale";
    // Quatre millions de signatures : une lecture par semaine suffit.
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override int ReaderVersion => 4;

    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        const string folder = "https://data.assemblee-nationale.fr/static/openData/repository/17/loi/";
        return Task.FromResult<IReadOnlyList<RemoteFile>>(
            [new("17-textes", folder + "dossiers_legislatifs/Dossiers_Legislatifs.json.zip"), new("17", folder + "amendements_div_legis/Amendements.json.zip")]);
    }

    internal override DateOnly? PublishedOn(Stream content)
    {
        using var zip = OpenZip(content);
        return DateOnly.FromDateTime(zip.Entries.Max(e => e.LastWriteTime).DateTime);
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var zip = OpenZip(content);
        var signers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var json = Parse(entry);
            var rows = Assemblee.Child(json.RootElement, "amendement") is { } amendment ? ReadAmendment(amendment, entry.FullName, signers)
                : Assemblee.Child(json.RootElement, "document") is { } document ? ReadBill(document, entry.FullName) : [];
            foreach (var row in rows)
                yield return row;
        }
    }

    // Un rapport ou un avis n'est pas amendé : seuls les textes sont gardés.
    internal static IEnumerable<Row> ReadBill(JsonElement document, string file)
    {
        if (Text(document, "uid") is not { } id || !Amended().IsMatch(id) || Assemblee.Child(document, "titres") is not { } titles || Text(titles, "titrePrincipal") is not { } title)
            yield break;
        var page = Text(document, "dossierRef") is { } folder ? $"{Site}{Text(document, "legislature")}/dossiers/{folder}" : null;
        yield return new Activity(id, file, title, Bill, title)
        {
            Starts = SourceDate.Parse(Assemblee.Child(document, "cycleDeVie", "chrono") is { } dates ? Text(dates, "dateDepot") : null),
            Details = Attributes(("numéro", Amended().Match(id).Groups["number"].Value), ("page", page))
        };
    }

    private static IEnumerable<Row> ReadAmendment(JsonElement amendment, string file, Dictionary<string, PersonMention> signers)
    {
        var identification = Assemblee.Child(amendment, "identification");
        var signatures = Assemblee.Child(amendment, "signataires");
        if (Text(amendment, "uid") is not { } id || Text(amendment, "texteLegislatifRef") is not { } bill || identification is not { } named || Text(named, "numeroLong") is not { } number
            || signatures is not { } signed || Assemblee.Child(signed, "auteur") is not { } author)
        {
            yield return new Rejection(file, file, "amendement sans numéro, sans texte ou sans auteur");
            yield break;
        }
        var life = Assemblee.Child(amendment, "cycleDeVie") ?? default;
        var handled = Assemblee.Child(life, "etatDesTraitements") ?? default;
        var status = Text(life, "sort") ?? (Assemblee.Child(handled, "etat") is { } state ? Text(state, "libelle") : null);
        var place = Assemblee.Child(amendment, "pointeurFragmentTexte", "division") is { } division ? Text(division, "articleDesignationCourte") ?? Text(division, "titre") : null;
        var page = Text(named, "prefixeOrganeExamen") is { } scope && Address(bill, scope, number) is { } address ? $"{Site}{Text(amendment, "legislature")}/{address}" : $"{Site}opendata/{id}.json";
        var signer = Text(author, "typeAuteur");
        // Le Gouvernement signe en son nom : aucune personne n'en est l'auteur.
        var actors = signer == "Gouvernement" ? [] : (Text(author, "acteurRef") is { } first ? new[] { (Actor: first, Role: Author) } : [])
            .Concat(Assemblee.Each(Assemblee.Child(signed, "cosignataires", "acteurRef"), "").Select(c => (Actor: c.Item.ToString(), Role: Cosigner))).DistinctBy(s => s.Actor).ToArray();
        var activity = new Activity(id, file, $"Amendement n° {number}{(place is null ? "" : $", {place}")}", Kind, $"Amendement n° {number}")
        {
            Starts = SourceDate.Parse(Text(life, "dateDepot")), Status = status,
            Details = Attributes((BillKey, bill), (ParentKey, Text(amendment, "amendementParentRef")), (Decided, Text(life, "dateSort")?.Split('T')[0]), ("article", place), ("déposé_par", signer), (Signed, Digest(actors)), ("page", page))
        };
        yield return activity;

        foreach (var (actor, role) in actors)
        {
            if (!signers.TryGetValue(actor, out var person))
            {
                signers.Add(actor, person = new(actor, $"{file}, {actor}", actor, "", "", "") { Identifiers = [new("assemblee", actor)] });
                yield return person;
            }
            yield return new Participation($"{id}:{actor}", "signataires", role, activity, role) { Person = person };
        }
    }

    // « 86 (Rect) » : la page officielle porte le numéro seul.
    // Un budget a deux parties, chacune sous son texte : « I-CF933 » se lit à « 1255A/CION_FIN/CF933 », « II-CL133 » à « 0273C/CION_LOIS/CL133 ».
    internal static string? Address(string bill, string scope, string number)
    {
        if (Amended().Match(bill) is not { Success: true } match)
            return null;
        var (part, alone) = number.Split(' ')[0].Split('-', 2) switch { ["I", var rest] => ("A", rest), ["II", var rest] => ("C", rest), _ => ("", number.Split(' ')[0]) };
        return $"amendements/{int.Parse(match.Groups["number"].Value):D4}{part}/{scope}/{alone}";
    }

    // Un signataire de plus ou de moins fait une nouvelle version de l'amendement, qui remplace l'ancienne et ses signatures.
    internal static string? Digest(IEnumerable<(string Actor, string Role)> signers) => string.Join(' ', signers.Order().Select(s => $"{s.Role}:{s.Actor}")) is { Length: > 0 } list ? $"{Ids.From(list):N}" : null;

    // « PRJLANR5L17B0772 », « PIONANR5L17BTC2200 » : un texte de loi ou de résolution, et son numéro.
    [GeneratedRegex(@"^(?:PRJL|PION|PNRE)ANR5L\d+B(?:TC|TA)?(?<number>\d+)$")]
    private static partial Regex Amended();
}
