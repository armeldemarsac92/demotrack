using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Demotrack.Ingestion;

internal static class HatvpMobilityOpinionConnector
{
    private const int MaxPdfBytes = 4 * 1024 * 1024;
    private const int MaxPages = 32;

    public static bool IsOfficialPdf(Uri url) =>
        url is
        {
            IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, Host: "www.hatvp.fr", UserInfo.Length: 0,
            Query.Length: 0, Fragment.Length: 0
        } &&
        url.AbsolutePath.StartsWith("/wordpress/wp-content/uploads/", StringComparison.Ordinal) &&
        url.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public static async Task<byte[]> CollectAsync(HttpClient client, Uri url, CancellationToken token)
    {
        if (!IsOfficialPdf(url))
            throw new InvalidDataException("Le lien du catalogue ne désigne pas un PDF officiel de la HATVP.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri == url && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            throw new HttpRequestException("Le PDF officiel de l’avis est indisponible.", null, response.StatusCode);
        if (response.RequestMessage?.RequestUri != url ||
            response.StatusCode != HttpStatusCode.OK ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("La HATVP n’a pas renvoyé directement le PDF de l’avis.");

        await response.Content.LoadIntoBufferAsync(MaxPdfBytes, timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    public static bool Matches(byte[] pdfBytes, string approvedSha256, JsonElement input)
    {
        if (pdfBytes.Length is 0 or > MaxPdfBytes ||
            Convert.ToHexStringLower(SHA256.HashData(pdfBytes)) != approvedSha256 ||
            input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("excerpts", out var excerpts) ||
            excerpts.ValueKind != JsonValueKind.Array || excerpts.GetArrayLength() == 0)
            return false;

        try
        {
            using var pdf = PdfDocument.Open(pdfBytes, new ParsingOptions { UseLenientParsing = false });
            if (pdf.NumberOfPages is < 1 or > MaxPages)
                return false;

            byte[]?[] pages = new byte[pdf.NumberOfPages + 1][];
            foreach (var excerpt in excerpts.EnumerateArray())
            {
                if (excerpt.ValueKind != JsonValueKind.Object || !excerpt.TryGetProperty("page", out var pageNumber) ||
                    pageNumber.ValueKind != JsonValueKind.Number || !pageNumber.TryGetInt32(out var index) ||
                    index < 1 || index > pdf.NumberOfPages || !excerpt.TryGetProperty("lines", out var lines) ||
                    lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() == 0)
                    return false;

                var page = pages[index] ??= Encoding.UTF8.GetBytes(ContentOrderTextExtractor.GetText(pdf.GetPage(index), true));
                foreach (var line in lines.EnumerateArray())
                {
                    if (line.ValueKind != JsonValueKind.Object || !line.TryGetProperty("start_utf8_offset", out var start) ||
                        start.ValueKind != JsonValueKind.Number || !start.TryGetInt32(out var offset) ||
                        offset < 0 || offset >= page.Length || !line.TryGetProperty("text", out var content) ||
                        content.ValueKind != JsonValueKind.String || content.GetString() is not { Length: > 0 } lineText)
                        return false;

                    var bytes = Encoding.UTF8.GetBytes(lineText);
                    if (!page.AsSpan(offset).StartsWith(bytes))
                        return false;
                }
            }

            return true;
        }
        catch (Exception error) when (error is PdfDocumentFormatException or PdfDocumentEncryptedException)
        {
            return false;
        }
    }
}
