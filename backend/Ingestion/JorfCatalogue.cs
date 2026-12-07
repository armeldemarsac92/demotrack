using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal readonly record struct JorfStockEdition(string Filename, DateTime EditionOrder)
{
    public string Url => JorfConnector.ExportBaseUrl + Filename;
}

internal sealed record JorfCatalogue(JorfStockEdition StockEdition, string[] DailyArchives)
{
    public string LatestStock => StockEdition.Filename;
}

internal sealed partial class JorfCatalogueReader(IHttpClientFactory clients)
{
    public async Task<JorfCatalogue> ReadAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(JorfConnector.Source);
        using var response = await client.GetAsync(JorfConnector.ExportBaseUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token);
        var listing = await response.Content.ReadAsStringAsync(timeout.Token);
        var files = ArchiveLinks().Matches(listing).Select(match => match.Groups[1].Value)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var file in files.Reverse())
        {
            if (JorfConnector.TryStockEditionOrder(file, out var editionOrder))
                return new JorfCatalogue(new JorfStockEdition(file, editionOrder),
                    files.Where(name => name.StartsWith("JORF_", StringComparison.Ordinal)).ToArray());
        }

        throw new InvalidDataException("Aucun stock officiel JORF dans le catalogue attendu.");
    }

    [GeneratedRegex(@"href=""((?:Freemium_jorf_global_|JORF_)[0-9]{8}-[0-9]{6}\.tar\.gz)""", RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveLinks();
}
