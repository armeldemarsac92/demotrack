using System.Net;
using Demotrack.Canonical;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using static Demotrack.Tests.PostgreSqlTest;

namespace Demotrack.Tests;

public sealed class CanonicalOutputCacheTests
{
    [PostgreSqlFact]
    public Task SharedCacheCannotPublishAnUnmappedRead() =>
        WithDatabase(async (dataSource, _) =>
        {
            async Task<WebApplication> StartAsync(bool publish, IOutputCacheStore? shared = null)
            {
                var builder = WebApplication.CreateSlimBuilder();
                builder.Logging.SetMinimumLevel(LogLevel.Error);
                builder.Services.AddSingleton(dataSource);
                builder.Services.AddSingleton<CanonicalReads>();
                builder.Services.AddOutputCache(options => options.AddBasePolicy(policy => policy.Cache()));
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

            await using var serving = await StartAsync(true);
            await using var disabled = await StartAsync(false, serving.Services.GetRequiredService<IOutputCacheStore>());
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
}
