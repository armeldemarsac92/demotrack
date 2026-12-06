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
        using var response = await client.GetAsync(JorfConnector.ExportBaseUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token);
        var listing = await response.Content.ReadAsStringAsync(timeout.Token);
        var files = ArchiveLinks().Matches(listing).Select(match => match.Groups[1].Value).Distinct().Order().ToArray();
        var stock = files.LastOrDefault(name => name.StartsWith("Freemium_", StringComparison.Ordinal))
            ?? throw new InvalidDataException("Aucun stock officiel JORF dans le catalogue attendu.");
        return new JorfCatalogue(stock, files.Where(name => name.StartsWith("JORF_", StringComparison.Ordinal)).ToArray());
    }

    [GeneratedRegex(@"href=""((?:Freemium_jorf_global_|JORF_)[0-9]{8}-[0-9]{6}\.tar\.gz)""", RegexOptions.CultureInvariant)]
    private static partial Regex ArchiveLinks();
}
