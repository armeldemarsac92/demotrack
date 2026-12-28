using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Unicode;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Demotrack.Core.Collect;
using Demotrack.Core.Reading;

namespace Demotrack.Core.Sources;

// Les comptes rendus des séances du Sénat depuis le 18 mai 2004. Avant, le fichier ne désigne pas les orateurs. Ceux des commissions ne sont pas publiés en données ouvertes.
// Le Sénat les réunit dans une archive de 550 Mo, refaite chaque nuit : seule la partie de chaque séance est demandée.
internal sealed class InterventionsSenat : Source
{
    private const string Archive = "https://data.senat.fr/data/debats/cri.zip", First = "cri/d20040518.xml";
    // Un compte rendu récent est d'abord provisoire.
    private const int Recent = 30;
    private const int Tail = 1 << 19;

    // Où se trouve chaque séance dans l'archive du jour : la liste et les téléchargements qui la suivent lisent la même.
    private IReadOnlyDictionary<string, (long Start, long Length)> places = new Dictionary<string, (long, long)>();

    internal override string Name => "senat-interventions";
    internal override string License => "Licence ouverte du Sénat (data.senat.fr/licence) · Sénat";
    internal override TimeSpan Every => TimeSpan.FromDays(7);
    internal override TimeSpan Pause => TimeSpan.FromMilliseconds(500);
    internal override int ReaderVersion => 1;

    internal override async Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token)
    {
        places = (await DirectoryAsync(client, token)).ToDictionary(e => e.Name, e => (e.Start, e.Length));
        var sittings = places.Keys.Where(n => n.EndsWith(".xml", StringComparison.Ordinal) && string.CompareOrdinal(n, First) >= 0).Order(StringComparer.Ordinal).ToArray();
        return [.. sittings.Select((name, i) => new RemoteFile(name[5..13], $"{Archive}#{name}", DateOnly.ParseExact(name[5..13], "yyyyMMdd"), Archived: i < sittings.Length - Recent))];
    }

    internal override async Task<Stream> OpenAsync(HttpClient client, RemoteFile file, CancellationToken token)
    {
        var (start, length) = places[file.Url[(file.Url.IndexOf('#') + 1)..]];
        // L'en-tête d'un fichier, puis son contenu compressé.
        var header = await RangeAsync(client, new(start, start + 29), token);
        var at = start + 30 + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28));
        return new DeflateStream(new MemoryStream(await RangeAsync(client, new(at, at + length - 1), token)), CompressionMode.Decompress);
    }

    // La table des matières est à la fin de l'archive.
    private static async Task<IReadOnlyList<(string Name, long Start, long Length)>> DirectoryAsync(HttpClient client, CancellationToken token)
    {
        var tail = await RangeAsync(client, new(null, Tail), token);
        var end = tail.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        if (end < 0)
            throw new InvalidDataException("Les comptes rendus du Sénat ne sont plus dans une archive zip.");
        var entries = new List<(string, long, long)>();
        var at = end - BinaryPrimitives.ReadInt32LittleEndian(tail.AsSpan(end + 12));
        for (var left = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10)); left > 0; left--)
        {
            var entry = tail.AsSpan(at);
            var (name, extra, comment) = (BinaryPrimitives.ReadUInt16LittleEndian(entry[28..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[30..]), BinaryPrimitives.ReadUInt16LittleEndian(entry[32..]));
            entries.Add((Encoding.UTF8.GetString(entry.Slice(46, name)), BinaryPrimitives.ReadUInt32LittleEndian(entry[42..]), BinaryPrimitives.ReadUInt32LittleEndian(entry[20..])));
            at += 46 + name + extra + comment;
        }
        return entries;
    }

    // Un serveur peut répondre par le fichier entier : la partie demandée en est tirée.
    private static async Task<byte[]> RangeAsync(HttpClient client, RangeItemHeaderValue range, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Archive) { Headers = { Range = new() { Ranges = { range } } } };
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        if (response.StatusCode == HttpStatusCode.PartialContent)
            return bytes;
        return range.From is { } from ? bytes[(int)from..(int)(range.To!.Value + 1)] : bytes[Math.Max(0, bytes.Length - (int)range.To!.Value)..];
    }

    internal override IEnumerable<Row> Read(Stream content, Edition edition)
    {
        // Ses balises ne sont pas toutes fermées : c'est du HTML.
        using var document = new HtmlParser().ParseDocument(Written(content));
        var day = edition.ExternalId;
        var page = $"https://www.senat.fr/seances/s{day[..6]}/s{day}/s{day}_mono.html";
        return [.. Speeches.Write($"senat-{day}", $"d{day}.xml", SourceDate.Parse($"{day[..4]}-{day[4..6]}-{day[6..]}")!, "senat", ReadSpeeches(document, page), [])];
    }

    // Le fichier annonce ISO-8859-1, mais les plus anciens sont en UTF-8.
    private static string Written(Stream content)
    {
        using var copy = new MemoryStream();
        content.CopyTo(copy);
        var bytes = copy.ToArray();
        return (Utf8.IsValid(bytes) ? Encoding.UTF8 : Encoding.Latin1).GetString(bytes);
    }

    private static IEnumerable<Speech> ReadSpeeches(IDocument document, string page)
    {
        var (topic, subject, part, place) = ("", (string?)null, (string?)null, (string?)null);
        foreach (var element in document.All)
            switch (element.LocalName)
            {
                case "cri:titres1":
                    // La présidence change au milieu d'un débat, sans changer de sujet.
                    if (Titled(element) is { } title && !title.StartsWith("présidence", StringComparison.OrdinalIgnoreCase))
                        (topic, subject, part) = (element.GetAttribute("parid") ?? "", title, null);
                    break;
                case "cri:titres2" or "cri:titres3":
                    if (Speeches.Clean(element.TextContent) is { Length: > 0 and <= 200 } heading)
                        (part, place) = (heading, element.GetAttribute("parid"));
                    break;
                case "cri:intervenant":
                    var quality = Speeches.Clean(element.GetAttribute("qua") ?? "");
                    if (subject is null || quality.StartsWith("président de séance", StringComparison.Ordinal) || element.GetAttribute("mat") is not { Length: > 0 } speaker
                        || element.GetAttribute("parid") is not ['p', 'a', 'r', '_', .. var paragraph] || element.GetAttribute("nom") is not { Length: > 0 } name)
                        break;
                    var (given, family) = Jorf.Split(Speeches.Clean(name));
                    var (about, matter, within) = Speeches.Asked(topic, subject, part, place);
                    yield return new(about, matter, within, speaker, element.GetAttribute("civ") ?? "", given, family, quality.Length == 0 ? null : quality, Said(element), $"{page}#int{paragraph}");
                    break;
            }
    }

    // En 2004 et 2005, le libellé manque ou n'est qu'un code (« eau_et_milieux_aquatiques ») : le titre se lit alors dans le texte, en minuscules comme les autres libellés.
    private static string? Titled(IElement heading)
    {
        var label = heading.GetAttribute("libelle");
        if (label?.Contains('_') == false)
            return Speeches.Clean(label);
        return Speeches.Clean(heading.TextContent) is { Length: > 0 } written ? written.ToLowerInvariant() : label is null ? null : Speeches.Clean(label.Replace('_', ' '));
    }

    // Le nom et la qualité ouvrent la prise de parole, les réactions de la salle la coupent.
    private static string Said(IElement speech)
    {
        var copy = (IElement)speech.Clone();
        foreach (var around in copy.QuerySelectorAll(".orateur_nom, .orateur_qualite, .info_entre_parentheses").ToArray())
            around.Remove();
        return Speeches.Clean(string.Join(' ', copy.QuerySelectorAll("p").Select(p => p.TextContent)));
    }
}
