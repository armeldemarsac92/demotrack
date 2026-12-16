using System.Text.RegularExpressions;

namespace Demotrack.Ingestion;

internal sealed record JorfCatalogue(string LatestStock, string[] DailyArchives);

internal sealed partial class JorfCatalogueReader(IHttpClientFactory clients)
{
    public async Task<JorfCatalogue> ReadAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(JorfConnector.Source);
        return await ReadAsync(client, timeout.Token);
    }

    internal static async Task<JorfCatalogue> ReadAsync(HttpClient client, CancellationToken token)
    {
        using var response = await JorfConnector.OpenStockResponseAsync(client, JorfConnector.ExportBaseUrl, token);
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, token);
        var listing = await response.Content.ReadAsStringAsync(token);
        var files = ArchiveLinks().Matches(listing).Select(match => match.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();
        var stock = files.LastOrDefault(name => JorfConnector.TryStockEditionOrder(name, out _))
            ?? throw new InvalidDataException("Aucun stock officiel JORF dans le catalogue attendu.");
        return new JorfCatalogue(stock, files.Where(name => name.StartsWith("JORF_", StringComparison.Ordinal)).ToArray());
    }

    [GeneratedRegex(@"\bhref=""((?:Freemium_jorf_global_|JORF_)[0-9]{8}-[0-9]{6}\.tar\.gz)""", RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveLinks();
}
