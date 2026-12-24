using System.Net;
using Demotrack.Core.Collect;

namespace Demotrack.Tests.Core;

internal sealed class FakeWeb : HttpMessageHandler
{
    internal Dictionary<string, string> Pages { get; } = [];
    internal List<string> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        Requests.Add(url);
        return Task.FromResult(Pages.TryGetValue(url, out var body)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

internal class FakeSource(string name, params RemoteFile[] files) : Source
{
    internal override string Name => name;
    internal override string License => "Licence ouverte 2.0";
    internal override Task<IReadOnlyList<RemoteFile>> ListAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>(files);
}
