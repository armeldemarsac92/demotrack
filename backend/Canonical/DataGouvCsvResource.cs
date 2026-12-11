using System.Net;

namespace Demotrack.Canonical;

internal static class DataGouvCsvResource
{
    private const string ResourceBaseUrl = "https://www.data.gouv.fr/api/1/datasets/r/";
    private const int MaximumBytes = 1024 * 1024;

    public static async Task<(byte[] Body, DateTimeOffset? ProviderUpdatedAt)> DownloadAsync(
        HttpClient client, string resourceId, string description, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var resource = await client.GetAsync(ResourceBaseUrl + resourceId, HttpCompletionOption.ResponseHeadersRead, token);
        if (resource.StatusCode == HttpStatusCode.OK)
            return await ReadBodyAsync(resource, description, token);

        if (resource.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
            HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect) ||
            resource.Headers.Location is not { IsAbsoluteUri: true } target ||
            target.Scheme != Uri.UriSchemeHttps || target.Host != "static.data.gouv.fr" ||
            !target.IsDefaultPort || target.UserInfo.Length != 0)
        {
            throw new InvalidDataException($"La redirection du fichier {description} est inattendue.");
        }

        using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, token);
        return await ReadBodyAsync(response, description, token);
    }

    private static async Task<(byte[] Body, DateTimeOffset? ProviderUpdatedAt)> ReadBodyAsync(
        HttpResponseMessage response, string description, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK || length is 0 or > MaximumBytes)
            throw new InvalidDataException($"La taille du fichier {description} est inattendue.");

        await response.Content.LoadIntoBufferAsync(MaximumBytes, token);
        var body = await response.Content.ReadAsByteArrayAsync(token);
        if (body.Length == 0 || length is { } expected && body.Length != expected)
            throw new InvalidDataException($"Le fichier {description} est incomplet.");

        return (body, response.Content.Headers.LastModified);
    }
}
