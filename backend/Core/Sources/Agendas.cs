using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les agendas publiés par l'Élysée depuis mai 2017 et par les deux ministères qui en font un jeu de données ouvert.
// Une page corrigée devient une nouvelle édition : l'écriture précédente reste, avec sa pièce.
// Seule une personne nommée avec sa fonction est reprise. « Entretien avec le Premier ministre » ne nomme personne.
internal sealed partial class Agendas : Source
{
    internal const string Kind = "rendez-vous", Host = "reçoit", Guest = "participant", Hour = "heure", Type = "type";
    private const string Presidency = "elysee", Education = "education", Research = "recherche";
    private static readonly string[] Months = ["janvier", "fevrier", "mars", "avril", "mai", "juin", "juillet", "aout", "septembre", "octobre", "novembre", "decembre"];

    internal override string Name => "agendas";
    internal override string License => "Licence ouverte · Présidence de la République et ministères";
    internal override int ReaderVersion => 1;
    internal override TimeSpan Pause => TimeSpan.FromMilliseconds(500);

    // La page d'accueil ne propose que les derniers mois. Les plus anciens ont une adresse de même forme.
    // Un mois passé depuis plus de deux mois ne change plus. Les autres pages sont relevées chaque jour.
    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var listed = Listed().Matches(await client.GetStringAsync("https://www.elysee.fr/agenda", token))
            .Select(m => new DateOnly(int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture), Array.IndexOf(Months, m.Groups["month"].Value) + 1, 1)).Distinct().Order().ToArray();
        if (listed.Length == 0)
            throw new InvalidDataException("L'agenda de l'Élysée ne propose plus ses mois.");
        var (first, oldest, newest) = (new DateOnly(2017, 5, 1), listed[0], listed[^1]);
        var older = Enumerable.Range(0, Math.Max(0, (oldest.Year - first.Year) * 12 + oldest.Month - first.Month)).Select(first.AddMonths);
        return
        [
            .. older.Concat(listed).Select(m => new RemoteFile($"{Presidency}-{m:yyyy-MM}", $"https://www.elysee.fr/agenda-{Months[m.Month - 1]}-{m.Year}", Archived: m < newest.AddMonths(-3))),
            new(Education, "https://data.education.gouv.fr/api/explore/v2.1/catalog/datasets/fr-en-agenda-ministre-education-nationale/exports/json"),
            new(Research, "https://data.enseignementsup-recherche.gouv.fr/api/explore/v2.1/catalog/datasets/fr-esr-agenda-ministre/exports/json")
        ];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var institution = edition.ExternalId switch
        {
            Education => "Ministère de l'Éducation nationale", Research => "Ministère de l'Enseignement supérieur, de la Recherche et de l'Espace", _ => "Présidence de la République"
        };
        var host = new OrgMention(edition.ExternalId.Split('-')[0], "agenda", $"Agenda publié : {institution}", institution);
        yield return host;
        var ministers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in edition.ExternalId is Education or Research ? Exported(content, edition) : Published(content, edition))
        {
            if (entry.Key is null)
            {
                yield return new Rejection(entry.Locator, entry.Locator, "rendez-vous sans date ni objet");
                continue;
            }
            var excerpt = $"{entry.Day}{(entry.Time is null ? "" : $", {entry.Time}")}. {entry.Subject}";
            var activity = new Activity(entry.Key, entry.Locator, excerpt, Kind, entry.Subject)
            {
                Starts = SourceDate.Parse(entry.Day), Status = Dropped().IsMatch(entry.Subject) ? Activity.Cancelled : null, Details = Attributes((RencontresCommission.Service, institution), (Hour, entry.Time), (Type, entry.Type), (Activity.Versions, "gardées"), ("page", entry.Page))
            };
            yield return activity;
            yield return new Participation($"{entry.Key}:{host.Key}", entry.Locator, excerpt, activity, Host) { Org = host };
            if (entry.Minister is { } name && Jorf.Split(name) is { Family.Length: > 0 } split)
            {
                var minister = new PersonMention($"{host.Key}:{Build.Names.Label(name)}", entry.Locator, excerpt, name, split.Given, split.Family);
                if (ministers.Add(minister.Key))
                    yield return minister;
                yield return new Participation($"{entry.Key}:{minister.Key}", entry.Locator, excerpt, activity, Host) { Person = minister };
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var person in Named(entry.Subject).Where(p => seen.Add(Build.Names.Label($"{p.Given} {p.Family}"))))
                foreach (var row in AuditionsAssemblee.Write(activity, entry.Subject, person, Guest))
                    yield return row;
        }
    }

    // Avec une civilité, « Entretien avec Mme X, ministre », ou sans, « Entretien avec Y, Président de Z ».
    internal static IEnumerable<Heard> Named(string subject)
    {
        var stated = AuditionsAssemblee.People(subject);
        var plain = Plain().Matches(subject).ToArray();
        return stated.Concat(plain.Select((m, i) =>
            {
                var (given, family) = Jorf.Split(m.Groups["name"].Value);
                var quality = AuditionsAssemblee.Stated(subject[(m.Index + m.Length)..(i + 1 < plain.Length ? plain[i + 1].Index : subject.Length)]);
                return new Heard(0, null, given, family, quality, quality is null ? null : AuditionsAssemblee.Organization(quality), false, false);
            })).Where(p => p.Family.Length > 0 && p.Quality is not null)
            // « Premier ministre du Japon » : le pays, et non les services du Premier ministre français.
            .Select(p => Abroad().Match(p.Quality!) is { Success: true } country ? p with { Organization = country.Groups["country"].Value } : p);
    }

    private sealed record Entry(string? Key, string Locator, string Day, string? Time, string? Type, string Subject, string? Page, string? Minister = null);

    private static IEnumerable<Entry> Published(Stream content, Edition edition)
    {
        using var reader = new StreamReader(content);
        var html = reader.ReadToEnd();
        // Un rendez-vous n'a pas de numéro : son jour, son heure et son rang le désignent. Un objet corrigé garde donc sa place.
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match day in Day().Matches(html))
            foreach (Match item in Item().Matches(day.Groups["items"].Value))
            {
                var date = $"20{day.Groups["y"].Value}-{day.Groups["m"].Value}-{day.Groups["d"].Value}";
                var (time, subject) = (Said(Time().Match(item.Value)), Said(Subject().Match(item.Value)));
                if (subject is null)
                    continue;
                var place = $"{Presidency}:{date}:{time ?? "sans heure"}";
                ranks[place] = ranks.GetValueOrDefault(place) + 1;
                yield return new($"{place}:{ranks[place]}", $"d-{date[2..].Replace("-", "", StringComparison.Ordinal)}, {time}", date, time, Said(Nature().Match(item.Value)), subject, edition.Url);
            }
    }

    private static string? Said(Match match) => match.Success && Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(match.Groups[1].Value, " ")), " ").Trim() is { Length: > 0 } text ? text : null;

    private static IEnumerable<Entry> Exported(Stream content, Edition edition)
    {
        using var json = JsonDocument.Parse(content);
        foreach (var (item, i) in json.RootElement.EnumerateArray().Select((item, i) => (item, i)))
            if (Text(item, "dtstart") is null)
                yield return new(null, $"$[{i}]", "", null, null, "", null);
            else if (Text(item, "uid") is { } id && Text(item, "dtstart") is { Length: >= 10 } start && (Text(item, "summary") ?? Text(item, "description")) is { } subject)
                yield return new($"{edition.ExternalId}:{id}", $"$[{i}], {id}", Date(start, Text(item, "dtend")), null, null, Spaces().Replace(subject, " "), null, Text(item, "agenda"));
    }

    // La Recherche écrit tantôt l'heure de Paris, tantôt l'heure UTC, sans le dire : aucune n'est reprise.
    // Une journée entière y est à minuit, heure de Paris, donc la veille au soir en UTC, sans fin.
    private static string Date(string start, string? end) =>
        end is null && DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && TimeZoneInfo.ConvertTime(at, Paris) is { Hour: 0, Minute: 0 } midnight
            ? midnight.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : start[..10];

    private static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    [GeneratedRegex("href=\"/agenda-(?<month>janvier|fevrier|mars|avril|mai|juin|juillet|aout|septembre|octobre|novembre|decembre)-(?<year>20\\d\\d)\"", Options)]
    private static partial Regex Listed();

    [GeneratedRegex("id=\"d-(?<y>\\d\\d)(?<m>\\d\\d)(?<d>\\d\\d)\">(?<items>.*?)</section>", Options | RegexOptions.Singleline)]
    private static partial Regex Day();

    [GeneratedRegex("<div class=\"list-table__content\">.*?(?=<div class=\"list-table__content\">|\\z)", Options | RegexOptions.Singleline)]
    private static partial Regex Item();

    [GeneratedRegex("list-table__hour\">(.*?)</span>", Options | RegexOptions.Singleline)]
    private static partial Regex Time();

    [GeneratedRegex("list-table__type[^>]*>(.*?)</span>", Options | RegexOptions.Singleline)]
    private static partial Regex Nature();

    [GeneratedRegex("class=\"m-b-n\">(.*?)</div>", Options | RegexOptions.Singleline)]
    private static partial Regex Subject();

    [GeneratedRegex("<[^>]+>", Options)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", Options)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\A\W*(?:\w+\W+){0,2}annulée?\b|\bannulée?\W*\z", Options | RegexOptions.IgnoreCase)]
    private static partial Regex Dropped();

    // Un nom sans civilité n'est lu que si une fonction le suit.
    [GeneratedRegex("""
        (?<=(?:\b(?:avec|de|et|à|par)|[,:])\s|\bd['’])
        (?!(?:MM?\.|Mmes?\b|Mlles?\b|[EÉ]tat\sde|Son\s|Messieurs|Mesdames|Monsieur|Madame|Sa\s|Leurs\s))(?<name>\p{Lu}[\p{L}'’.-]+(?:\s(?:de|du|la|von|van|der|bin|ben|al|el|ould|dos|da|di))*(?:\s\p{Lu}[\p{L}'’.-]*(?:\s(?:de|du|la|von|van|der|bin|ben|al|el|ould|dos|da|di))*){1,5})
        (?=\s?,\s(?i:ancien(?:ne)?\s|co-?)?(?i:président|premi[eè]re?\sministre|vice-|ministre|chanceli|roi\b|reine\b|prince|émir|emir|sultan|secrétaire|direct(?:eur|rice)|gouverneure?\b|maire\b|député|sénat(?:eur|rice)|haute?[ -]|commissaire|chef|délégué|conseill|représentant|ambassad|fondat|défenseur|envoyé|administrat|coordonnat|garde\sdes|archevêque|cardinal|patriarche|leader|ceo\b|pdg\b))
        """, Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Plain();

    [GeneratedRegex(@"\A(?i:vice-)?(?i:premi(?:er|ère)[ -]ministre)\s(?:(?i:de la|du|de l['’]|des|de|d['’])\s?)(?<country>\p{Lu}.*)\z", Options)]
    private static partial Regex Abroad();
}
