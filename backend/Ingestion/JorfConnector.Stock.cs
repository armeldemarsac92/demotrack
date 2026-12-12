using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed partial class JorfConnector
{
    private const int MaxIndexBytes = 512 * 1024;
    private const long MaxStockBytes = 4L * 1024 * 1024 * 1024;
    private const long MaxStockTarBytes = 32L * 1024 * 1024 * 1024;
    private const int MaxStockEntries = 15_000_000;
    // The complete November 2026 stock retains 338 MiB with signature delegations enabled.
    private const long MaxStockRetainedBytes = 384L * 1024 * 1024;

    internal Task<JorfSnapshot> ReadFullStockAsync(
        CancellationToken cancellationToken, JorfStockEdition? edition = null, bool captureMeasureArticles = false) =>
        ReadLatestStockAsync((1990, null), cancellationToken, edition, captureMeasureArticles);

    private async Task<JorfSnapshot> ReadLatestStockAsync(
        (int FirstYear, int? LastYear)? years, CancellationToken cancellationToken, JorfStockEdition? edition = null,
        bool captureMeasureArticles = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        using var client = clients.CreateClient(Source);
        var (archiveName, editionOrder) = edition ?? await FindLatestStockAsync(client, timeout.Token);
        var date = DateOnly.FromDateTime(editionOrder);
        if (years?.LastYear > date.Year)
        {
            throw new ArgumentException($"Le dernier stock JORF est daté du {IsoDate(date)}. Les années doivent être comprises entre 1990 et {date.Year.ToString(CultureInfo.InvariantCulture)}.", "archiveName");
        }

        var (selector, window) = StockWindow(years, date);
        var url = ExportBaseUrl + archiveName;
        using var response = await OpenStockResponseAsync(client, url, timeout.Token);
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is <= 0 or > MaxStockBytes)
        {
            throw new InvalidDataException("Le fichier de stock JORF a une taille invalide.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var archive = new StockReadStream(input, MaxStockBytes, timeout.Token, sha256);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new StockReadStream(gzip, MaxStockTarBytes, timeout.Token);
        using var activity = Telemetry.Activities.StartActivity("ingestion.parse");
        var parsed = await ParseAsync(tar, "jorf/global/", window, stock: true, timeout.Token, captureMeasureArticles);
        // The tar reader stops at its end marker. Drain gzip and hash the full HTTP body.
        await tar.CopyToAsync(Stream.Null, timeout.Token);
        await archive.CopyToAsync(Stream.Null, timeout.Token);
        if (contentLength is { } expected && archive.BytesRead != expected)
        {
            throw new InvalidDataException("Le téléchargement du stock JORF est incomplet.");
        }

        Telemetry.DownloadBytes.Add(archive.BytesRead, new KeyValuePair<string, object?>("source", Source));
        return CreateSnapshot(parsed, archiveName, url, editionOrder, Convert.ToHexStringLower(sha256.GetHashAndReset()),
            new JorfStockWindow(selector, window.Start, window.End)) with
        {
            ProviderUpdatedAt = response.Content.Headers.LastModified?.ToUniversalTime(),
        };
    }

    private static (string Selector, PublicationWindow Window) StockWindow(
        (int FirstYear, int? LastYear)? years, DateOnly archiveDate)
    {
        if (years is not { } range)
        {
            return ("stock", PublicationWindow.Recent(archiveDate));
        }

        var start = new DateOnly(range.FirstYear, 1, 1);
        var lastYear = range.LastYear ?? archiveDate.Year;
        var end = lastYear == archiveDate.Year ? archiveDate : new DateOnly(lastYear, 12, 31);
        var selector = range.FirstYear == lastYear
            ? FormattableString.Invariant($"stock:{range.FirstYear}")
            : FormattableString.Invariant($"stock:{range.FirstYear}-{lastYear}");
        return (selector, new PublicationWindow(start, end, AllowUndatedStructure: false));
    }

    internal static bool TryStockEditionOrder(string filename, out DateTime order)
    {
        order = default;
        var name = StockFilename().Match(filename);
        return name.Success &&
            DateTime.TryParseExact(name.Groups["timestamp"].ValueSpan, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out order) && order.Year >= 1990;
    }

    private static async Task<JorfStockEdition> FindLatestStockAsync(
        HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await OpenStockResponseAsync(client, ExportBaseUrl, cancellationToken);
        if (response.Content.Headers.ContentLength > MaxIndexBytes)
        {
            throw new InvalidDataException("L’index des stocks JORF dépasse la limite de taille.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var index = new MemoryStream();
        await CopyBoundedAsync(input, index, MaxIndexBytes, cancellationToken);
        var html = Encoding.UTF8.GetString(index.GetBuffer(), 0, (int)index.Length);
        string? latestName = null;
        DateTime latestDate = default;
        foreach (Match link in IndexLink().Matches(html))
        {
            var name = link.Groups["filename"].Value;
            if (TryStockEditionOrder(name, out var date) && date > latestDate)
            {
                latestName = name;
                latestDate = date;
            }
        }

        if (latestName is null)
        {
            throw new InvalidDataException("L’index DILA ne contient aucun stock JORF.");
        }

        return new JorfStockEdition(latestName, latestDate);
    }

    private static async Task<HttpResponseMessage> OpenStockResponseAsync(
        HttpClient client, string url, CancellationToken cancellationToken)
    {
        using var activity = Telemetry.Activities.StartActivity("ingestion.download");
        var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.OK && response.RequestMessage?.RequestUri == new Uri(url))
        {
            return response;
        }

        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException("Réponse inattendue du serveur de stocks JORF.", null, status);
    }

    [GeneratedRegex(@"\bhref=""(?<filename>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex IndexLink();

    [GeneratedRegex(@"\AFreemium_jorf_global_(?<timestamp>[0-9]{8}-[0-9]{6})\.tar\.gz\z", RegexOptions.CultureInvariant)]
    private static partial Regex StockFilename();

    private sealed class StockRetention
    {
        private long estimatedBytes;

        // Charge retained strings, arrays and overhead for the join indexes, not the streamed XML.
        public void Add(long bytes)
        {
            if ((estimatedBytes += bytes) > MaxStockRetainedBytes)
            {
                throw new InvalidDataException("Le stock JORF dépasse le budget de mémoire des données à rapprocher.");
            }
        }
    }

    private sealed class StockReadStream(
        Stream inner, long maximumBytes, CancellationToken cancellationToken, IncrementalHash? hash = null) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = inner.Read(buffer);
            return Count(buffer[..read]);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken readCancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), readCancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken readCancellationToken = default)
        {
            readCancellationToken.ThrowIfCancellationRequested();
            var read = await inner.ReadAsync(buffer, cancellationToken);
            return Count(buffer.Span[..read]);
        }

        private int Count(ReadOnlySpan<byte> buffer)
        {
            BytesRead += buffer.Length;
            if (BytesRead > maximumBytes)
            {
                throw new InvalidDataException("Le flux de stock JORF dépasse la limite de taille.");
            }

            hash?.AppendData(buffer);
            return buffer.Length;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
