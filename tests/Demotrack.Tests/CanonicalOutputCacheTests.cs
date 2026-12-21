using System.Net;
using Dapper;
using Demotrack.Canonical;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

// pg_current_snapshot() also sees writes by tests in other databases on this server.
[CollectionDefinition(nameof(OutputCacheCollection), DisableParallelization = true)]
public sealed class OutputCacheCollection;

[Collection(nameof(OutputCacheCollection))]
public sealed class CanonicalOutputCacheTests
{
    [PostgreSqlFact]
    public Task SharedCacheCannotPublishAnUnmappedRead() =>
        WithDatabase(async (dataSource, _) =>
        {
            await using var serving = await StartAsync(dataSource, true);
            await using var disabled = await StartAsync(dataSource, false, serving.Services.GetRequiredService<IOutputCacheStore>());
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Host = "localhost";
            const string path = "/api/canonical/entities?kind=person&limit=1";
            using var first = await client.GetAsync(serving.Urls.Single() + path);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            using var cached = await client.GetAsync(serving.Urls.Single() + path);
            Assert.NotNull(cached.Headers.Age);
            using var hidden = await client.GetAsync(disabled.Urls.Single() + path);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.Null(hidden.Headers.Age);
        });

    [PostgreSqlFact]
    public Task ProofExpiryInvalidatesTheSharedEntryWithoutAWrite() =>
        WithDatabase(async (dataSource, db) =>
        {
            await using var serving = await StartAsync(dataSource, true);
            using var client = new HttpClient { BaseAddress = new Uri(serving.Urls.Single()) };
            const string path = "/api/canonical/entities?kind=person&limit=1";
            using var initial = await client.GetAsync(path);
            initial.EnsureSuccessStatusCode();

            await db.ExecuteAsync("""
                WITH document AS (
                    INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license, collected_at, sha256)
                    VALUES ('hatvp-parliament-proofs', 'test', '1', 'HATVP', 'Index', 'https://example.org/', 'test', now(), repeat('a', 64))
                    RETURNING id
                ), proof AS (
                    INSERT INTO ingestion.hatvp_parliament_reference
                        (id, actor_key, dossier_url, xml_filename, last_index_id, active_since, xml_document_id, proved_at, valid_until)
                    SELECT 'hatvp:parliament-reference:' || repeat('b', 64), 'assemblee:person:PA1',
                        'https://www.hatvp.fr/pages_nominatives/exemple', 'test.xml', id, now(), id, now(), now() + interval '3 seconds'
                    FROM document RETURNING id, xml_document_id
                )
                INSERT INTO ingestion.hatvp_parliament_xml_proof (reference_id, document_id, declaration_id, declaration_version)
                SELECT id, xml_document_id, gen_random_uuid()::text, '1' FROM proof
                """);
            using var refreshed = await client.GetAsync(path);
            refreshed.EnsureSuccessStatusCode();
            Assert.Null(refreshed.Headers.Age);
            using var warm = await client.GetAsync(path);
            Assert.NotNull(warm.Headers.Age);

            await db.ExecuteAsync("SELECT pg_sleep(extract(epoch FROM valid_until - clock_timestamp())) FROM ingestion.hatvp_parliament_reference");
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.IfModifiedSince = warm.Headers.Date;
            using var after = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            Assert.Null(after.Headers.Age);
            using var reused = await client.GetAsync(path);
            Assert.NotNull(reused.Headers.Age);
        });

    private static async Task<WebApplication> StartAsync(NpgsqlDataSource dataSource, bool publish, IOutputCacheStore? shared = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.Services.AddSingleton(dataSource);
        builder.Services.AddSingleton<CanonicalReads>();
        builder.Services.AddOutputCache(CanonicalOutputCache.Policy);
        if (shared is not null)
            builder.Services.AddSingleton(shared);
        var app = builder.Build();
        CanonicalOutputCache.Use(app);
        if (publish)
            CanonicalReads.MapCanonicalReads(app);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        return app;
    }
}
