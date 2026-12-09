using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    internal static async Task<HistoricalRecusalCollection> ReadStockRecusalsAsync(HttpClient client,
        RecusalRegister register, string collectedAt, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var (archiveName, editionOrder) = await FindLatestStockAsync(client, timeout.Token);
        if (register.Decrees.Length == 0)
        {
            return new HistoricalRecusalCollection(archiveName, editionOrder, collectedAt, register.ProviderUpdatedAt,
                register.Document.Sha256, [], 0, 0, 0, 0, register.Rejected, register.Duplicates);
        }

        using var download = Telemetry.Activities.StartActivity("ingestion.download");
        download?.SetTag("source", RecusalConnector.Source);
        using var response = await OpenStockResponseAsync(client, ExportBaseUrl + archiveName, timeout.Token);
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is <= 0 or > MaxStockBytes)
        {
            throw new InvalidDataException("Le fichier de stock JORF a une taille invalide.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var archive = new StockReadStream(input, MaxStockBytes, timeout.Token);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new StockReadStream(gzip, MaxStockTarBytes, timeout.Token);
        using var parse = Telemetry.Activities.StartActivity("ingestion.parse");
        parse?.SetTag("source", RecusalConnector.Source);
        var matches = await ReadRecusalArticlesAsync(tar, register.Decrees, archiveName, DateOnly.FromDateTime(editionOrder),
            collectedAt, timeout.Token);
        await tar.CopyToAsync(Stream.Null, timeout.Token);
        await archive.CopyToAsync(Stream.Null, timeout.Token);
        if (contentLength is { } expected && archive.BytesRead != expected)
        {
            throw new InvalidDataException("Le téléchargement du stock JORF est incomplet.");
        }

        Telemetry.DownloadBytes.Add(archive.BytesRead, new KeyValuePair<string, object?>("source", RecusalConnector.Source));
        var measures = matches.Values.Select(match => match.Measure).OfType<HistoricalRecusal>().ToArray();
        return new HistoricalRecusalCollection(archiveName, editionOrder, collectedAt, register.ProviderUpdatedAt,
            register.Document.Sha256, measures, register.Decrees.Length, matches.Values.Count(match => match.Ambiguous),
            register.Decrees.Length - matches.Count, matches.Values.Count(match => match is { Measure: null, Ambiguous: false }),
            register.Rejected, register.Duplicates);
    }

    private static async Task<Dictionary<string, RecusalArchiveMatch>> ReadRecusalArticlesAsync(Stream tar,
        IReadOnlyList<RegisteredRecusal> register, string archiveName, DateOnly edition, string collectedAt,
        CancellationToken token)
    {
        const string prefix = "jorf/global/";
        const string articlePrefix = prefix + "article/JORF/ARTI/";
        const int probeBytes = 4 * 1024;
        var decrees = register.ToDictionary(decree => decree.ActNumber, StringComparer.Ordinal);
        var matches = new Dictionary<string, RecusalArchiveMatch>(StringComparer.Ordinal);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes
        };
        var buffer = new byte[MaxXmlBytes];
        var entries = 0;
        using var reader = new TarReader(tar, leaveOpen: true);
        while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
        {
            if (++entries > MaxStockEntries)
            {
                throw new InvalidDataException("L’archive JORF dépasse la limite d’entrées.");
            }

            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !entry.Name.StartsWith(articlePrefix, StringComparison.Ordinal) ||
                !entry.Name.EndsWith(".xml", StringComparison.Ordinal))
            {
                continue;
            }

            if (entry.Length is <= 0 or > MaxXmlBytes || entry.DataStream is not { } entryData)
            {
                throw new InvalidDataException("Une entrée XML JORF a une taille invalide.");
            }

            var length = (int)entry.Length;
            var bytesRead = Math.Min(length, probeBytes);
            await entryData.ReadExactlyAsync(buffer.AsMemory(0, bytesRead), token);
            if (!MayContainRecusalArticle(buffer.AsSpan(0, bytesRead), decrees))
            {
                continue;
            }

            await entryData.ReadExactlyAsync(buffer.AsMemory(bytesRead, length - bytesRead), token);
            using var xml = new MemoryStream(buffer, 0, length, writable: false);
            using var xmlReader = XmlReader.Create(xml, settings);
            var article = XElement.Load(xmlReader, LoadOptions.PreserveWhitespace);
            var meta = article.Element("META");
            var common = meta?.Element("META_COMMUN");
            var context = article.Element("CONTEXTE")?.Element("TEXTE");
            var id = Field(common, "ID");
            var relativePath = entry.Name[prefix.Length..];
            var cid = Attribute(context, "cid");
            var number = Attribute(context, "num");
            if (number is null || !decrees.TryGetValue(number, out var decree) || article.Name != "ARTICLE" || Field(common, "ORIGINE") != "JORF" || id is null ||
                !ArticleId().IsMatch(id) || id != Path.GetFileNameWithoutExtension(relativePath) ||
                relativePath != Field(common, "URL") ||
                Field(meta?.Element("META_SPEC")?.Element("META_ARTICLE"), "NUM") != "1" ||
                Attribute(context, "nature") != "DECRET" ||
                Attribute(context, "date_signature") != decree.SignedAt || cid is null || !TextId().IsMatch(cid) ||
                !RecusalConnector.MatchesArchiveReference(decree, cid, Attribute(context, "nor")))
            {
                continue;
            }

            // A second original Article 1 for the same verified reference invalidates that candidate.
            if (matches.ContainsKey(number))
            {
                matches[number] = new RecusalArchiveMatch(null, Ambiguous: true);
                continue;
            }

            var measure = ReadHistoricalRecusal(article, context!, edition, decree, archiveName, id, cid,
                entry.Name, collectedAt, buffer.AsSpan(0, length));
            matches.Add(number, new RecusalArchiveMatch(measure));
        }

        return matches;
    }

    private sealed record RecusalArchiveMatch(HistoricalRecusal? Measure, bool Ambiguous = false);

    // Only exclude entries whose compact DILA metadata is unambiguous. Other XML spellings,
    // including single quotes, entities and headers beyond the probe, go through the XML reader.
    private static bool MayContainRecusalArticle(ReadOnlySpan<byte> payload,
        IReadOnlyDictionary<string, RegisteredRecusal> decrees)
    {
        var metaEnd = payload.IndexOf("</META>"u8);
        if (metaEnd < 0 || payload[..metaEnd].IndexOf("<!"u8) >= 0)
        {
            return true;
        }

        var article = ReadCompactValue(payload[..metaEnd], "<META_ARTICLE>"u8, "</META_ARTICLE>"u8);
        if (article.StartsWith("<NUM/>"u8) || article.StartsWith("<NUM />"u8))
        {
            return false;
        }

        var ordinal = ReadCompactValue(article, "<NUM>"u8, "</NUM>"u8);
        if (ordinal.IsEmpty || ordinal.IndexOfAny("<&"u8) >= 0)
        {
            return true;
        }

        if (!ordinal.SequenceEqual("1"u8))
        {
            return false;
        }

        var context = payload[(metaEnd + "</META>"u8.Length)..].TrimStart(" \t\r\n"u8);
        if (!context.StartsWith("<CONTEXTE>"u8))
        {
            return true;
        }

        var text = context["<CONTEXTE>"u8.Length..].TrimStart(" \t\r\n"u8);
        var textEnd = text.IndexOf((byte)'>');
        if (!text.StartsWith("<TEXTE "u8) || textEnd < 0 || text[..textEnd].IndexOf((byte)'\'') >= 0)
        {
            return true;
        }

        var nature = ReadCompactValue(text[..textEnd], " nature=\""u8, "\""u8);
        var number = ReadCompactValue(text[..textEnd], " num=\""u8, "\""u8);
        return nature.IsEmpty || number.IsEmpty || nature.IndexOf((byte)'&') >= 0 || number.IndexOf((byte)'&') >= 0 ||
            (nature.SequenceEqual("DECRET"u8) && decrees.ContainsKey(Encoding.UTF8.GetString(number)));
    }

    private static ReadOnlySpan<byte> ReadCompactValue(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> open,
        ReadOnlySpan<byte> close)
    {
        var start = payload.IndexOf(open);
        if (start < 0)
        {
            return default;
        }

        var content = payload[(start + open.Length)..];
        var end = content.IndexOf(close);
        return end < 0 ? default : content[..end].Trim(" \t\r\n"u8);
    }

    private static HistoricalRecusal? ReadHistoricalRecusal(XElement article, XElement context, DateOnly edition,
        RegisteredRecusal decree, string archiveName, string id, string cid, string path, string collectedAt,
        ReadOnlySpan<byte> payload)
    {
        var titles = context.Elements("TITRE_TXT").Where(element => Attribute(element, "id_txt") == cid).ToArray();
        var content = article.Element("BLOC_TEXTUEL")?.Element("CONTENU");
        var publishedAt = ParseDate(Attribute(context, "date_publi"));
        if (titles.Length != 1 || content is null || publishedAt is not { } publication || publication > edition ||
            string.CompareOrdinal(IsoDate(publication), decree.SignedAt) < 0)
        {
            return null;
        }

        var title = titles[0].Value.Trim();
        var passage = string.Join(' ', ArticleLines(content).SelectMany(line =>
            line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        if (RecusalConnector.ReadArchiveMeasure(title, decree, passage) is not { } measure)
        {
            return null;
        }

        // The earliest documented LEGI version gives the effective date of the original JORF article.
        var effectiveAt = article.Elements("VERSIONS").Elements("VERSION").Elements("LIEN_ART")
            .Where(link => Attribute(link, "origine") == "LEGI" && Attribute(link, "num") == "1")
            .Select(link => ParseDate(Attribute(link, "debut"))).Where(date => date >= publication).Min();
        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        var url = $"https://www.legifrance.gouv.fr/jorf/article_jo/{id}";
        var document = new SourceDocument($"{RecusalConnector.Source}:{id}:{hash}",
            "Direction de l’information légale et administrative (DILA)", "JORF – Lois et décrets", id, url,
            title, collectedAt, IsoDate(publication), archiveName, "Licence ouverte Etalab 2.0", hash);
        return new HistoricalRecusal(decree.Id, decree.ActNumber, measure.Role, measure.Scope, measure.TransferTo,
            decree.SignedAt, document, $"Article 1 · {id} ({archiveName}) · {path}",
            $"https://www.legifrance.gouv.fr/jorf/id/{cid}", decree.ReferenceUrl,
            effectiveAt is { } effective ? IsoDate(effective) : null,
            passage, measure.Basis);
    }
}
