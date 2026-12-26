using System.Net;

namespace Demotrack.Core.Collect;

// Le jeu d'exemple : les mêmes adresses que les sources, servies depuis un dossier. Rien n'est téléchargé.
internal sealed class Sample(string folder) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var url = request.RequestUri!;
        var path = Path.Combine(folder, url.Host, Uri.UnescapeDataString(url.AbsolutePath).TrimStart('/'));
        if (path.EndsWith('/') || Directory.Exists(path))
            path = Path.Combine(path, "index.html");
        return Task.FromResult(File.Exists(path)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
