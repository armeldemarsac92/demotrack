using System.Globalization;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Demotrack.Graph;
using Demotrack.Ingestion;

namespace Demotrack.Workers;

internal sealed class DailyImportWorker(
    IServiceProvider services, IConfiguration configuration, IHttpClientFactory clients, GraphStore graph,
    TimeProvider clock, ILogger<DailyImportWorker> logger) : BackgroundService
{
    private sealed record Job(string Name, Func<CancellationToken, Task<bool>> Run);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Sync:Enabled", true))
        {
            return;
        }

        if (configuration.GetValue<bool>("Sync:RunOnStart"))
        {
            await RunScheduledAsync(stoppingToken);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            var hour = Math.Clamp(configuration.GetValue("Sync:HourUtc", 5), 0, 23);
            var start = new DateTimeOffset(now.Date.AddHours(hour), TimeSpan.Zero);
            if (start <= now)
            {
                start = start.AddDays(1);
            }

            logger.LogInformation("Prochain cycle de synchronisation à {ScheduledAt}", start);
            await Task.Delay(start - now, clock, stoppingToken);
            await RunScheduledAsync(stoppingToken);
        }
    }

    private async Task RunScheduledAsync(CancellationToken token)
    {
        try
        {
            await RunOnceAsync(token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogError(exception, "Cycle de synchronisation interrompu");
        }
    }

    public async Task<bool> RunOnceAsync(CancellationToken token)
    {
        async Task<bool> RefreshAssemblyAsync(CancellationToken cancellationToken)
        {
            bool actors = await ProbeAsync("assemblee", AssembleeConnector.ExportUrl,
                services.GetRequiredService<AssembleeImport>().RunAsync, cancellationToken);
            if (!actors) return false;
            bool votes = await RefreshDependentAsync(AssembleeVotes.Source, AssembleeConnector.Source, AssembleeConnector.VotesUrl,
                ct => services.GetRequiredService<ParliamentVotesImport>().RunAsync(AssembleeVotes.Source,
                    AssembleeConnector.Source, services.GetRequiredService<AssembleeVotes>().ReadAsync(ct), ct), cancellationToken);
            bool amendments = await RefreshDependentAsync(AmendmentsConnector.AssembleeSource, AssembleeConnector.Source,
                AmendmentsConnector.AssembleeUrl, ct => services.GetRequiredService<AmendmentsImport>()
                    .RunAsync(AmendmentsConnector.AssembleeSource, ct), cancellationToken);
            return votes && amendments;
        }

        async Task<bool> RefreshSenateAsync(CancellationToken cancellationToken)
        {
            bool actors = await ProbeAsync("senat", SenatConnector.ExportUrl,
                services.GetRequiredService<SenatImport>().RunAsync, cancellationToken);
            if (!actors) return false;
            bool votes = await RefreshDependentAsync(SenatVotes.Source, SenatConnector.Source, SenatConnector.VotesUrl,
                ct => services.GetRequiredService<ParliamentVotesImport>().RunAsync(SenatVotes.Source,
                    SenatConnector.Source, services.GetRequiredService<SenatVotes>().ReadAsync(ct), ct), cancellationToken);
            bool amendments = await RefreshDependentAsync(AmendmentsConnector.SenatSource, SenatConnector.Source,
                AmendmentsConnector.SenatUrl, ct => services.GetRequiredService<AmendmentsImport>()
                    .RunAsync(AmendmentsConnector.SenatSource, ct), cancellationToken);
            return votes && amendments;
        }

        Job[] jobs =
        [
            new("dila", ct => ProbeAsync("dila", DilaConnector.ExportUrl, services.GetRequiredService<DilaImport>().RunAsync, ct)),
            new("hatvp", ct => ProbeAsync("hatvp", HatvpConnector.ExportUrl, services.GetRequiredService<HatvpImport>().RunAsync, ct)),
            new("jorf", RefreshJorfAsync),
            new("lobbying", ct => ProbeAsync("lobbying", LobbyingConnector.ExportUrl, services.GetRequiredService<LobbyingImport>().RunAsync, ct)),
            new("assemblee", RefreshAssemblyAsync),
            new("senat", RefreshSenateAsync),
            new("decp", RefreshDecpAsync),
            new("ethics", ct => ProbeAsync("ethics", EthicsConnector.CatalogueUrl,
                cancellation => services.GetRequiredService<PreventionImport>().RunAsync("ethics", cancellation), ct)),
            new("recusals", RefreshRecusalsAsync),
            new("biographies", async ct =>
            {
                var manifest = Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath);
                var verified = await services.GetRequiredService<BiographyImport>().RunAsync(manifest, ct);
                return verified && await services.GetRequiredService<WikidataImport>().RunAsync(ct);
            }),
            new("entreprises", RefreshCompaniesAsync)
        ];

        var failures = 0;
        await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
            async (job, cancellationToken) =>
            {
                if (!configuration.GetValue($"Sync:Sources:{job.Name}", true))
                {
                    return;
                }

                if (!await CheckAsync(job.Name, job.Run, cancellationToken))
                    Interlocked.Increment(ref failures);
            });
        foreach (var source in await graph.FreshnessAsync(token))
        {
            if (source.TryGetValue("lastSuccessfulAt", out var value) && value is string timestamp &&
                DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var successfulAt))
            {
                Telemetry.SourceAge.Record((clock.GetUtcNow() - successfulAt).TotalSeconds,
                    new KeyValuePair<string, object?>("source", source["source"]));
            }
        }
        return failures == 0;
    }

    private async Task<bool> CheckAsync(string source, Func<CancellationToken, Task<bool>> run, CancellationToken token)
    {
        bool completed;
        try
        {
            completed = await run(token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogError(exception, "Synchronisation {Source} interrompue", source);
            completed = false;
        }
        await RecordCheckAsync(source, completed ? "checked" : "failed", token);
        return completed;
    }

    private async Task RecordCheckAsync(string source, string status, CancellationToken token)
    {
        Telemetry.SourceChecks.Add(1, new TagList { { "source", source }, { "status", status } });
        await graph.RecordSourceCheckAsync(source, clock.GetUtcNow().ToString("O"), status, null, token);
    }

    private Task<bool> RefreshDependentAsync(string source, string actorSource, string url,
        Func<CancellationToken, Task<bool>> import, CancellationToken token) =>
        CheckAsync(source, async ct =>
        {
            var bound = await graph.IsBoundToCurrentActorsAsync(source, actorSource, ct);
            return await ProbeAsync(source, url, import, ct, force: !bound);
        }, token);

    private async Task<bool> RefreshDecpAsync(CancellationToken token)
    {
        var followed = await graph.FollowedDecpFilenamesAsync(token);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var editions = await services.GetRequiredService<DecpConnector>().ReadEditionsAsync(today, followed, token);
        var importer = services.GetRequiredService<DecpImport>();
        var success = true;
        foreach (var edition in editions)
        {
            var current = await graph.GetCurrentDecpPublicationAsync($"decp-{edition.Month}.json", token);
            if (edition.PublishedAt is not null && current is { IdentifiersValidated: true } &&
                current.Url == edition.Url && current.PublishedAt == edition.PublishedAt)
            {
                continue;
            }

            success &= await importer.RunAsync(edition.Month, token);
        }
        return success;
    }

    private async Task<bool> RefreshJorfAsync(CancellationToken token)
    {
        var connector = services.GetRequiredService<JorfCatalogueReader>();
        var import = services.GetRequiredService<JorfImport>();
        var catalogue = await connector.ReadAsync(token);
        var filenames = await graph.ImportedJorfFilenamesAsync(token);
        var stock = filenames.Where(name => name.StartsWith("Freemium_", StringComparison.Ordinal)).Max();
        if (stock is null)
        {
            if (!await import.RunAsync("stock", token)) return false;
            stock = catalogue.LatestStock;
        }

        var boundary = stock["Freemium_jorf_global_".Length..^7];
        var completed = true;
        foreach (var archive in catalogue.DailyArchives
            .Where(name => string.CompareOrdinal(name[5..^7], boundary) >= 0)
            .Except(filenames, StringComparer.Ordinal).Take(96))
        {
            completed &= await import.RunAsync(archive, token);
        }

        return completed;
    }

    private async Task<bool> RefreshRecusalsAsync(CancellationToken token)
    {
        var catalogue = await services.GetRequiredService<JorfCatalogueReader>().ReadAsync(token);
        var previous = await graph.GetSourceValidatorAsync("recusals-stock", token);
        if (previous?.Etag == catalogue.LatestStock)
        {
            return true;
        }

        var success = await services.GetRequiredService<PreventionImport>().RunAsync("recusals", token);
        if (success)
        {
            await graph.RecordSourceCheckAsync("recusals-stock", clock.GetUtcNow().ToString("O"),
                "checked", new SourceValidator(catalogue.LatestStock, null), token);
        }
        return success;
    }

    private async Task<bool> RefreshCompaniesAsync(CancellationToken token)
    {
        var importer = services.GetRequiredService<EntrepriseImport>();
        var success = true;
        foreach (var siren in await graph.EnrichedSirensAsync(token))
        {
            var imported = await importer.RunAsync(siren, token);
            success &= imported;
            if (imported)
            {
                await graph.RecordSourceCheckAsync("entreprises:" + siren, clock.GetUtcNow().ToString("O"), "checked", null, token);
            }
        }

        return success;
    }

    private async Task<bool> ProbeAsync(
        string source, string url, Func<CancellationToken, Task<bool>> import, CancellationToken token, bool force = false)
    {
        var previous = force ? null : await graph.GetSourceValidatorAsync(source, token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var client = clients.CreateClient("source-check");
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        if (EntityTagHeaderValue.TryParse(previous?.Etag, out var etag))
        {
            request.Headers.IfNoneMatch.Add(etag);
        }
        if (DateTimeOffset.TryParse(previous?.LastModified, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            request.Headers.IfModifiedSince = date;
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return true;
        }
        if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return await import(token);
        }

        response.EnsureSuccessStatusCode();
        var current = new SourceValidator(response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if ((current.Etag is not null || current.LastModified is not null) && current == previous)
        {
            return true;
        }

        var imported = await import(token);
        if (imported)
        {
            await graph.RecordSourceCheckAsync(source, clock.GetUtcNow().ToString("O"), "checked", current, token);
        }
        return imported;
    }
}
