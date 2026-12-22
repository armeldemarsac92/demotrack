using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Dapper;
using Demotrack.Canonical;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Demotrack.Tests;

internal sealed class FilingResponses(params object[] pages) : HttpMessageHandler, IHttpClientFactory
{
    private readonly Queue<object> pending = new(pages);
    internal List<string> Requests { get; } = [];

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests.Add(Uri.UnescapeDataString(request.RequestUri!.Query));
        var response = pending.Dequeue() switch
        {
            string body => new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") },
            HttpStatusCode status => new HttpResponseMessage(status),
            _ => throw new InvalidOperationException()
        };
        response.RequestMessage = request;
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
        return Task.FromResult(response);
    }

    internal static async Task DeliverAsync(IdentityProjection projection, NpgsqlConnection db, string source)
    {
        var pending = await db.QueryAsync<(Guid Id, long Revision)>("""
            SELECT b.id, b.revision FROM ingestion.batch b
            JOIN events.event_journal j ON j.import_id = b.id JOIN events.outbox o USING (event_id)
            LEFT JOIN events.consumer_receipts c ON c.event_id = j.event_id AND c.consumer_name = 'canonical_identity'
            WHERE b.source = @source AND c.event_id IS NULL ORDER BY b.revision DESC
            """, new { source });
        foreach (var batch in pending)
            await projection.ProjectAsync(ObservationBatchAccepted.Create(batch.Id, source, batch.Revision), default);
    }

    internal async Task<SnapshotResult?> ImportAsync(NpgsqlDataSource dataSource, IConfiguration config,
        string source, TimeProvider? clock = null)
    {
        var registrations = new ServiceCollection().AddLogging().AddSingleton(dataSource).AddSingleton(config)
            .AddSingleton<TimeProvider>(clock ?? TimeProvider.System).AddSingleton<JournalRecovery>();
        CanonicalHost.RegisterImports(registrations, [source]);
        registrations.AddSingleton<IHttpClientFactory>(this);
        await using var services = registrations.BuildServiceProvider();
        return await CanonicalHost.ImportAsync(services, source, default);
    }
}
