using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les comptes rendus des séances de l'Assemblée d'octobre 2011 à juin 2022, publiés au Journal officiel. La suite se lit chez l'Assemblée (InterventionsAssemblee).
// Un lien donne le numéro officiel de l'orateur. Quand il manque, l'orateur garde le numéro qu'il a ailleurs dans le même fichier, si son nom n'en a qu'un.
internal sealed partial class DebatsAssemblee : Source
{
    private const string Folder = "https://echanges.dila.gouv.fr/OPENDATA/Debats/AN/";
    private const int FirstYear = 2011, LastYear = 2022;
    private static readonly DateOnly End = new(2022, 6, 22), Fourteenth = new(2012, 6, 20), Fifteenth = new(2017, 6, 21);

    internal override string Name => "assemblee-debats";
    internal override string License => "Licence ouverte · DILA, Assemblée nationale";
    internal override TimeSpan Every => TimeSpan.FromDays(30);
    internal override TimeSpan Pause => TimeSpan.FromMilliseconds(500);
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        var files = new List<RemoteFile>();
        for (var year = FirstYear; year <= LastYear; year++)
            files.AddRange(Archive().Matches(await client.GetStringAsync($"{Folder}{year}/", token)).Select(m => m.Groups["name"].Value).Distinct()
                .Select(name => new RemoteFile(name, $"{Folder}{year}/{name}.taz", Archived: true)));
        return files;
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        var speakers = new Dictionary<string, PersonMention>(StringComparer.Ordinal);
        foreach (var (name, file) in Files(content).Where(f => f.Name.StartsWith("CRI", StringComparison.OrdinalIgnoreCase)))
        {
            var publication = XElement.Load(new MemoryStream(file));
            var known = publication.Descendants("Orateur").Select(o => (Name: Named(o), Id: Number(o))).Where(o => o.Id is not null).ToLookup(o => o.Name, o => o.Id!);
            var unknown = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (report, index) in publication.Descendants("CompteRendu").Select((r, i) => (r, i)))
            {
                if (Day(publication, report) is not { } day)
                {
                    yield return new Rejection($"{name}#{index}", name, "compte rendu sans date");
                    continue;
                }
                if (day >= End)
                    continue;
                var number = Sitting(report);
                var id = $"debats-{day:yyyyMMdd}-{number ?? $"rang{index}"}";
                foreach (var row in Speeches.Write(id, name, SourceDate.Parse(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))!, "assemblee",
                    ReadSpeeches(report, Page(publication, report, day, number) ?? edition.Url, known, unknown), speakers))
                    yield return row;
            }
            foreach (var speaker in unknown.Order(StringComparer.Ordinal))
                yield return new Rejection($"{name}:{speaker}", name, "orateur sans numéro officiel");
        }
    }

    // Une archive tar, parfois compressée, parfois dans une autre.
    private static IEnumerable<(string Name, byte[] Content)> Files(Stream content)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        var bytes = copy.ToArray();
        using var tar = new TarReader(bytes is [0x1f, 0x8b, ..] ? new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress) : new MemoryStream(Lzw.Is(bytes) ? Lzw.Expand(bytes) : bytes));
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.DataStream is not { } data)
                continue;
            if (entry.Name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
                foreach (var inner in Files(data))
                    yield return inner;
            else
            {
                using var file = new MemoryStream();
                data.CopyTo(file);
                yield return (Path.GetFileName(entry.Name), file.ToArray());
            }
        }
    }

    private static IEnumerable<Speech> ReadSpeeches(XElement report, string page, ILookup<string, string> known, HashSet<string> unknown)
    {
        var (section, subject, part, place) = ((XElement?)null, (string?)null, (string?)null, (string?)null);
        foreach (var opening in report.Descendants("Para").Where(p => p.Element("Orateur") is not null))
        {
            // Une suspension de séance ne change pas de sujet.
            if (opening.Ancestors("Section").FirstOrDefault() is { } current && current != section)
            {
                section = current;
                if (Title(section) is { } title && !Suspended(title))
                    (subject, part, place) = (title, null, null);
            }
            if (opening.Parent != section && opening.Parent is { } inner && Title(inner) is { } heading && !Suspended(heading))
                (part, place) = (heading, Ident(inner.Element("TitreStruct")));
            var (speaker, written) = (opening.Element("Orateur")!, Named(opening.Element("Orateur")!));
            if (subject is null || section is null || written.Split(' ', 2) is not [("M." or "Mme" or "Mlle") and var civility, [var initial, ..] name] || !char.IsUpper(initial))
                continue;
            if ((Number(speaker) ?? (known[written].Distinct().ToArray() is [var only] ? only : null)) is not { } number)
            {
                unknown.Add(written);
                continue;
            }
            var (given, family) = Jorf.Split(name.Split(" (")[0]);
            var (about, matter, within) = Speeches.Asked(Ident(section.Element("TitreStruct")) ?? subject, subject, part, place);
            yield return new(about, matter, within, $"PA{number}", civility, given, family, Quality(speaker), Said(opening), $"{page}#{Ident(opening)}");
        }
    }

    // Le paragraphe où l'orateur prend la parole, et les suivants jusqu'au prochain orateur. Les réactions de la salle n'en sont pas.
    private static string Said(XElement opening) => Speeches.Clean(string.Join(' ', opening.ElementsAfterSelf()
        .TakeWhile(e => e.Name.LocalName is "Nota" || e.Name.LocalName is "Para" && e.Element("Orateur") is null).Where(e => e.Name.LocalName is "Para")
        .Select(Spoken).Prepend(Spoken(opening).TrimStart(' ', '\u00a0', ',', '.'))));

    private static string Spoken(XElement paragraph)
    {
        var quality = paragraph.Element("Orateur") is { } speaker && Quality(speaker) is not null ? speaker.ElementsAfterSelf().First() : null;
        return Readable(string.Concat(paragraph.DescendantNodes().OfType<XText>()
            .Where(t => !t.Ancestors().TakeWhile(a => a != paragraph).Any(a => a.Name.LocalName == "Orateur" || a == quality || Reaction(a))).Select(t => t.Value)));
    }

    private static bool Reaction(XElement element) => element.Name.LocalName == "QualiteMouvement" && element.Value.TrimStart().StartsWith('(');

    // « M. Razzy Hammadi, » puis « rapporteur » : la virgule annonce la qualité.
    private static string? Quality(XElement speaker) => Readable(speaker.Value).TrimEnd().EndsWith(',') && speaker.ElementsAfterSelf().FirstOrDefault() is { Name.LocalName: "QualiteMouvement" } next
        && !Reaction(next) && Speeches.Clean(Readable(next.Value)).Trim('.', ',', ' ') is { Length: > 0 } quality ? quality : null;

    private static string Named(XElement speaker) => Speeches.Clean(Readable(speaker.Value)).TrimEnd('.', ',', ' ', ':');
    private static string? Number(XElement speaker) => Card().Match(speaker.Attribute("href")?.Value ?? "") is { Success: true } card ? card.Groups["id"].Value : null;
    private static string? Title(XElement section) => section.Element("TitreStruct")?.Element("Intitule") is { } title && Speeches.Clean(Readable(title.Value)) is { Length: > 0 } text ? text : null;
    private static bool Suspended(string title) => title.StartsWith("Suspension et reprise", StringComparison.Ordinal);
    private static string? Ident(XElement? element) => (element?.Attribute("idsyceron") ?? element?.Attribute("Ident"))?.Value;

    // Le fichier écrit l'espace insécable fine avec un caractère de contrôle.
    private static string Readable(string text) => text.Replace('\u0080', ' ');

    private static DateOnly? Day(XElement publication, XElement report) =>
        (report.Element("Metadonnees") ?? publication.Element("Metadonnees"))?.Element("dateSeance")?.Value is { Length: >= 10 } date
        && DateOnly.TryParseExact(date[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private static string Session(XElement report) => Speeches.Clean(report.Descendants("Session").FirstOrDefault()?.Value ?? "");

    private static string? Sitting(XElement report) => report.Element("Metadonnees")?.Element("numSeance")?.Value is { Length: > 0 } number ? number
        : Leading().Match(Session(report)) is { Success: true } written ? written.Value : null;

    // La page lisible porte la session, l'année où elle finit et le rang de la séance : « 14/cri/2011-2012-extra/20121018.asp ».
    private static string? Page(XElement publication, XElement report, DateOnly day, string? number)
    {
        var session = Session(report);
        var years = Years().Match(publication.Element("Metadonnees")?.Element("SessionParlementaire")?.Value ?? session);
        if (!years.Success || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var rank))
            return null;
        var extra = !session.Contains("extraordinaire", StringComparison.OrdinalIgnoreCase) ? 0 : Second().IsMatch(session) ? 2 : 1;
        var term = day < Fourteenth ? 13 : day < Fifteenth ? 14 : 15;
        var folder = $"{years.Groups["first"].Value}-{years.Groups["last"].Value}{extra switch { 0 => "", 1 => "-extra", _ => "-extra2" }}";
        return $"https://www.assemblee-nationale.fr/{term}/cri/{folder}/{years.Groups["last"].Value}{extra * 1000 + rank:0000}.asp";
    }

    [GeneratedRegex(@"href=""(?<name>AN_[0-9_]+)\.taz""")]
    private static partial Regex Archive();

    [GeneratedRegex(@"/fiches_id/(?:PA)?(?<id>[0-9]+)\.asp")]
    private static partial Regex Card();

    [GeneratedRegex(@"\A[0-9]+")]
    private static partial Regex Leading();

    [GeneratedRegex(@"(?<first>20[0-9]{2})\D(?<last>20[0-9]{2})")]
    private static partial Regex Years();

    [GeneratedRegex(@"\b(?:deuxième|seconde|2e) session\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Second();
}
