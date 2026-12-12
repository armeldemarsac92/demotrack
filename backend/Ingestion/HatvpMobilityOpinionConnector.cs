using System.Net;
using System.Security.Cryptography;
using System.Text;
using Demotrack.Canonical;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Ingestion;

internal sealed record HatvpMobilityOpinion(string Sha256, DateTimeOffset CollectedAt);

internal sealed class HatvpMobilityOpinionConnector(IHttpClientFactory clients, TimeProvider clock)
{
    public const string Source = "hatvp-mobility-opinions";
    private const int MaxPdfBytes = 4 * 1024 * 1024;

    public static bool IsOfficialPdf(Uri url) =>
        url is { Scheme: "https", IsDefaultPort: true, Host: "www.hatvp.fr", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0 } &&
        url.AbsolutePath.StartsWith("/wordpress/wp-content/uploads/", StringComparison.Ordinal) &&
        url.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public async Task<(MobilityDocumentReadingDocument? Document, HatvpMobilityOpinion? Unavailable)> ReadDocumentAsync(
        EthicsOpinionObservation opinion, CancellationToken token)
    {
        var url = new Uri(opinion.ReferenceUrl);
        if (!IsOfficialPdf(url))
            throw new InvalidDataException("Le lien du catalogue ne désigne pas un PDF officiel de la HATVP.");

        var collectedAt = clock.GetUtcNow();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Source);
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri != url)
            throw new InvalidDataException("Le lien de l’avis HATVP a été redirigé.");

        if (response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
            return (null, new HatvpMobilityOpinion(Hash(Encoding.UTF8.GetBytes($"{url}:unavailable")), collectedAt));

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/pdf")
            throw new InvalidDataException("La HATVP n’a pas renvoyé directement le PDF de l’avis.");

        await response.Content.LoadIntoBufferAsync(MaxPdfBytes, timeout.Token);
        var payload = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        Telemetry.DownloadBytes.Add(payload.Length, new KeyValuePair<string, object?>("source", Source));
        try
        {
            using var pdf = PdfDocument.Open(payload, new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is < 1 or > 32)
                throw new InvalidDataException("La pagination de l’avis HATVP dépasse les limites de lecture.");

            var pages = Enumerable.Range(1, pdf.NumberOfPages)
                .Select(index => ReadPage(pdf, index, timeout.Token)).ToArray();
            timeout.Token.ThrowIfCancellationRequested();
            return (new MobilityDocumentReadingDocument(opinion, Hash(payload), pages, collectedAt), null);
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException)
        {
            throw new InvalidDataException("Le PDF de l’avis HATVP ne permet pas une lecture documentaire fiable.", error);
        }
    }

    private static string ReadPage(PdfDocument document, int index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ContentOrderTextExtractor.GetText(document.GetPage(index), true);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
