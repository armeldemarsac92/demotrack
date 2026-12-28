using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les questions des eurodéputés à la Commission, au Conseil et aux autres institutions depuis 2019, avec les mêmes types que celles des députés.
// Seules celles d'un élu de France sont gardées.
internal sealed class QuestionsEuropeennes : Source
{
    private const int AtOnce = 50;

    private static readonly Dictionary<string, string> Types = new()
    {
        ["QUESTION_WRITTEN"] = "question écrite", ["QUESTION_WRITTEN_PRIORITY"] = "question écrite prioritaire", ["QUESTION_ORAL"] = "question orale", ["INTERPELLATION_MAJOR"] = "grande interpellation"
    };
    private static readonly Dictionary<string, string> Institutions = new()
    {
        ["COM"] = "Commission européenne", ["EU_COMMISSION"] = "Commission européenne", ["CS"] = "Conseil de l’Union européenne", ["EU_COUNCIL"] = "Conseil de l’Union européenne", ["CONSIL"] = "Conseil de l’Union européenne",
        ["HRVP"] = "Haut représentant de l’Union pour les affaires étrangères", ["HRUFASP"] = "Haut représentant de l’Union pour les affaires étrangères"
    };

    internal override string Name => "parlement-europeen-questions";
    internal override string License => "CC BY 4.0 · Parlement européen";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override string Keeping => VotesEuropeens.Members;
    // Pas de LLM ici : les fichiers ne sont relus que si la liste des élus change.
    internal override bool Asks => true;
    internal override int ReaderVersion => 1;

    // Une réponse peut tarder : seules les questions d'il y a deux ans et plus ne sont plus demandées.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var files = new List<RemoteFile>();
        await foreach (var (year, questions) in VotesEuropeens.YearsAsync(client, "parliamentary-questions", "identifier", token))
            files.AddRange(questions.Select(q => Text(q, "identifier")!).Order(StringComparer.Ordinal).Chunk(AtOnce).Select((ids, i) =>
                new RemoteFile($"questions-{year}-{i + 1}", $"{VotesEuropeens.Api}parliamentary-questions/{string.Join(',', ids)}{VotesEuropeens.Format}&language=fr", Archived: year < DateTime.UtcNow.Year - 1)));
        return files;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var members = new VotesEuropeens.Mentions(edition.Kept);
        foreach (var (question, i) in Items(json.RootElement, "data"))
        {
            var place = $"$.data[{i}]";
            var authors = VotesEuropeens.Authors(question);
            if (!authors.Any(edition.Kept.Contains))
                continue;
            if (Text(question, "identifier") is not { } id || id.Split('-') is not [var letter, _, var year, var order] || !Types.TryGetValue(VotesEuropeens.Last(Text(question, "work_type")) ?? "", out var type)
                || SourceDate.Parse(Text(question, "document_date")) is not { } asked || !question.TryGetProperty("title_dcterms", out var titles) || Text(titles, "fr") is not { } title)
            {
                yield return new Rejection(place, place, "question sans numéro, sans date ou sans titre français");
                continue;
            }
            var number = $"{letter}-{order}/{year}";
            // Le portail cite parfois la réponse sans sa date : c'est une réponse quand même.
            var answered = Items(question, "inverse_answers_to").Any();
            var answer = Items(question, "inverse_answers_to").Select(a => Text(a.Item, "document_date")).Where(d => d is not null).Order(StringComparer.Ordinal).FirstOrDefault();
            var activity = new Activity(id, place, $"{char.ToUpperInvariant(type[0])}{type[1..]} {number} du {asked.Raw} : {title}", QuestionsAssemblee.Kind, title)
            {
                Starts = asked, Ends = SourceDate.Parse(answer),
                // La réponse à une question orale est donnée en séance : ce fichier n'en dit rien.
                Status = answered ? QuestionsAssemblee.Answered : type.Contains("écrite") ? QuestionsAssemblee.Waiting : null,
                Details = Attributes(("numéro", number), ("type", type), ("ministre", Asked(question)), ("page", VotesEuropeens.Page(id)))
            };
            yield return activity;
            foreach (var row in members.Taking(authors, activity, place, QuestionsAssemblee.Asker))
                yield return row;
        }
    }

    private static string? Asked(JsonElement question)
    {
        var asked = Items(question, "workHadParticipation").Where(p => VotesEuropeens.Roles(p.Item).Contains("ADDRESSEE"))
            .SelectMany(p => Strings(p.Item, "had_participant_organization")).Select(o => Institutions.GetValueOrDefault(VotesEuropeens.Last(o)!)).OfType<string>().Distinct();
        return string.Join(", ", asked);
    }
}

// Les prises de parole et les déclarations écrites en séance plénière. Le Parlement les publie sous cette forme depuis juillet 2021.
internal sealed class InterventionsEuropeennes : Source
{
    internal const string Kind = "intervention";
    internal const string Speaker = "orateur";
    // Le compte rendu d'une séance récente se complète encore.
    private const int AtOnce = 1000, Recent = 30;
    // Avant juillet 2021, le Parlement ne publie aucune intervention sous cette forme.
    private const string First = "2021-07-01";

    // La présidence de séance et les actes de procédure ne sont pas des prises de position.
    private static readonly Dictionary<string, string> Types = new() { ["PLENARY_DEBATE_SPEECH"] = "intervention en séance", ["PLENARY_DEBATE_WRITTEN_STATEMENT"] = "déclaration écrite" };

    internal override string Name => "parlement-europeen-interventions";
    internal override string License => "CC BY 4.0 · Parlement européen";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override string Keeping => VotesEuropeens.Members;
    internal override bool Asks => true;
    internal override int ReaderVersion => 1;

    // Une demande par jour de séance dont le compte rendu est paru. D'une page à l'autre, le Parlement change l'ordre et en répète : des interventions se perdraient.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var days = new List<string>();
        await foreach (var (_, sittings) in VotesEuropeens.YearsAsync(client, "meetings", "activity_id", token))
            days.AddRange(sittings.Where(s => Strings(s, "recorded_in_a_realization_of").Any(r => VotesEuropeens.Last(r)!.StartsWith("CRE-", StringComparison.Ordinal))).Select(s => Text(s, "activity_id")![^10..]));
        days.RemoveAll(day => string.CompareOrdinal(day, First) < 0);
        days.Sort(StringComparer.Ordinal);
        return [.. days.Distinct().Select((day, i) => new RemoteFile($"interventions-{day}",
            $"{VotesEuropeens.Api}speeches{VotesEuropeens.Format}&sitting-date={day}&sitting-date-end={day}&language=fr&offset=0&limit={AtOnce}", Archived: i < days.Count - Recent))];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        var members = new VotesEuropeens.Mentions(edition.Kept);
        if (json.RootElement.TryGetProperty("meta", out var meta) && int.Parse(Text(meta, "total")!, CultureInfo.InvariantCulture) > Items(json.RootElement, "data").Count())
            yield return new Rejection("$.meta", "$.meta", "journée incomplète : plus d'interventions que le Parlement n'en rend");
        foreach (var (speech, i) in Items(json.RootElement, "data"))
        {
            var place = $"$.data[{i}]";
            if (!speech.TryGetProperty("had_participation", out var taken) || !Types.TryGetValue(VotesEuropeens.Last(Text(speech, "had_activity_type")) ?? "", out var type))
                continue;
            var speakers = Strings(taken, "had_participant_person").Select(p => VotesEuropeens.Last(p)!).ToArray();
            if (!speakers.Any(edition.Kept.Contains))
                continue;
            if (Text(speech, "activity_id") is not { } id || SourceDate.Parse(Text(speech, "activity_date")) is not { } day || !speech.TryGetProperty("activity_label", out var labels) || Text(labels, "fr") is not { } title)
            {
                yield return new Rejection(place, place, "intervention sans date ou sans titre français");
                continue;
            }
            // « CRE-10-2025-10-08-OTH-2017041804830 », n° « 3-0236-0000 » : la page du compte rendu porte ce numéro.
            var record = Items(speech, "recorded_in_a_realization_of").Select(r => r.Item).FirstOrDefault();
            var page = record.ValueKind == JsonValueKind.Object && Text(record, "number") is { } number && Text(record, "identifier")?.Split("-OTH-") is [var report, _] ? $"{report}-INT-{number}" : null;
            var activity = new Activity(id, place, $"{char.ToUpperInvariant(type[0])}{type[1..]} du {day.Raw} : {title}", Kind, title)
            {
                Starts = day, Details = Attributes(("type", type), ("page", page is null ? "https://www.europarl.europa.eu/plenary/fr/debates-video.html" : VotesEuropeens.Page(page)))
            };
            yield return activity;
            foreach (var row in members.Taking(speakers, activity, place, Speaker))
                yield return row;
        }
    }
}

// Les amendements déposés en séance et en commission depuis juillet 2019, avec les mêmes types que ceux des députés.
// Le portail ne nomme pas toujours les signataires : ils sont lus dans le document lui-même, qui marque chaque nom, chaque numéro et chaque article.
internal sealed partial class AmendementsEuropeens : LookupSource
{
    internal const string List = "liste d'amendements", File = "fichier";

    internal override string Name => "parlement-europeen-amendements";
    internal override string License => "CC BY 4.0 · Parlement européen";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromSeconds(1);
    internal override string Asking => $"SELECT DISTINCT details->>'{File}' FROM core.activity WHERE kind = '{List.Replace("'", "''")}'";
    // Le document nomme les élus : le nom complet, tel que le Parlement l'écrit, donne leur numéro.
    internal override string Keeping => "SELECT DISTINCT i->>'value' || '|' || given_names || ' ' || family_name FROM core.person_mention m, jsonb_array_elements(m.identifiers) i WHERE m.source = 'parlement-europeen' AND i->>'authority' = 'europarl'";
    internal override bool Asks => true;
    internal override int ReaderVersion => 2;

    internal override IEnumerable<RemoteFile> Lookups(IEnumerable<string> asked) => asked.Order(StringComparer.Ordinal).Select(f => new RemoteFile(Path.GetFileNameWithoutExtension(f), f, Archived: true));

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        // Deux élus de même nom ne se distinguent pas ici : aucun des deux n'est retenu.
        var named = edition.Kept.Select(k => k.Split('|', 2)).GroupBy(k => Plain(k[1]), k => k[0]).Where(g => g.Distinct().Count() == 1).ToDictionary(g => g.Key, g => g.First());
        var members = new VotesEuropeens.Mentions(named.Values);
        var list = edition.ExternalId[..edition.ExternalId.LastIndexOf('_')];
        var text = Document(content);
        var parts = Part().Split(text);
        // En séance, le titre et la date sont répétés dans chaque amendement. En commission, l'en-tête les donne une fois.
        var bill = Bill(list, parts[0], parts.ElementAtOrDefault(1) ?? "");
        var billed = false;
        foreach (var part in parts.Skip(1))
        {
            var number = Marked(part, "NumAmA?");
            var signers = Signers().Matches(part).SelectMany(m => m.Groups[1].Value.Split([',', '\n'])).Select(n => (Actor: named.GetValueOrDefault(Plain(n)) ?? "", Written: n.Trim())).ToArray();
            if (signers.All(s => s.Actor.Length == 0))
                continue;
            if (number is null || bill is null)
            {
                yield return new Rejection($"{list}:{number}", list, "amendement sans numéro ou sans texte");
                continue;
            }
            if (!billed)
                yield return bill;
            billed = true;
            // Le premier signataire est l'auteur, qu'il soit élu de France ou non.
            var actors = signers.Select((s, i) => (s.Actor, Role: i == 0 ? AmendementsAssemblee.Author : AmendementsAssemblee.Cosigner)).Where(s => s.Actor.Length > 0).DistinctBy(s => s.Actor).ToArray();
            var place = string.Join(", ", Places().Matches(part).Select(m => m.Groups[1].Value.Trim()).Where(p => p is not ("" or "—")));
            var title = $"Amendement n° {number}";
            var activity = new Activity($"{list}:{number}", $"amendement {number}", $"{title}{(place.Length == 0 ? "" : $", {place}")}", AmendementsAssemblee.Kind, title)
            {
                Starts = SourceDate.Parse(Day(part) ?? Day(parts[0])),
                Details = Attributes((AmendementsAssemblee.BillKey, bill.Key), ("article", place), (AmendementsAssemblee.Signed, AmendementsAssemblee.Digest(actors)), ("page", Path.ChangeExtension(edition.Url, ".pdf")))
            };
            yield return activity;
            foreach (var (actor, role) in actors)
                foreach (var row in members.Taking([actor], activity, activity.Locator, role, signers.First(s => s.Actor == actor).Written))
                    yield return row;
        }
    }

    // « A-10-2026-0140-AM-003-012 » modifie « A10-0140/2026 ». En commission, le texte est désigné par sa procédure : « 2025/0524(COD) ».
    private static Activity? Bill(string list, string header, string first)
    {
        if ((Marked(header, "Titre") ?? Marked(first, "Titre")) is not { } title)
            return null;
        var filed = Filed().Match(list);
        var procedure = Marked(header, "RefProc") is { } reference ? reference + Marked(header, "RefTypeProc") : null;
        var number = filed.Success ? $"{filed.Groups[1]}{filed.Groups[2]}-{filed.Groups[4]}/{filed.Groups[3]}" : procedure;
        return new(filed.Success ? filed.Value : procedure ?? list, "Titre", title, AmendementsAssemblee.Bill, title)
        {
            Details = Attributes(("numéro", number), ("page", filed.Success ? VotesEuropeens.Page(filed.Value) : procedure is null ? null : $"https://oeil.secure.europarl.europa.eu/oeil/fr/procedure-file?reference={Uri.EscapeDataString(procedure)}"))
        };
    }

    // Le texte du document, une ligne par paragraphe. Les tirets et les espaces insécables comptent dans un nom composé.
    private static string Document(Stream content)
    {
        using var zip = OpenZip(content);
        using var part = zip.GetEntry("word/document.xml")!.Open();
        using var xml = XmlReader.Create(part, new() { DtdProcessing = DtdProcessing.Prohibit });
        var text = new System.Text.StringBuilder();
        while (xml.Read())
            if (xml.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace)
                text.Append(xml.Value);
            else if (xml is { NodeType: XmlNodeType.Element, LocalName: "noBreakHyphen" })
                text.Append('-');
            else if (xml is { NodeType: XmlNodeType.EndElement, LocalName: "p" } or { NodeType: XmlNodeType.Element, LocalName: "br" })
                text.Append('\n');
        return text.ToString();
    }

    private static string Plain(string name) => Build.Names.Label(name).Replace(" ", "");
    private static string? Marked(string text, string mark) => Regex.Match(text, $"<({mark})>(.*?)</\\1>", RegexOptions.Singleline) is { Success: true } found && found.Groups[2].Value.Trim() is { Length: > 0 } value ? value : null;
    private static string? Day(string text) => Dated().Match(text) is { Success: true } on ? on.Groups[1].Value : null;

    [GeneratedRegex("<AmendA?>")]
    private static partial Regex Part();
    [GeneratedRegex("<Members>(.*?)</Members>", RegexOptions.Singleline)]
    private static partial Regex Signers();
    [GeneratedRegex("<Article2?>(.*?)</Article2?>", RegexOptions.Singleline)]
    private static partial Regex Places();
    [GeneratedRegex(@"<Date>\{(\d\d/\d\d/\d{4})\}")]
    private static partial Regex Dated();
    [GeneratedRegex(@"^(A|B|RC)-(\d+)-(\d{4})-(\d+)")]
    private static partial Regex Filed();
}
