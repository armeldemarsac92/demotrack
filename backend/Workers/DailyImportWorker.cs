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
    private const int Concurrency = 2;
    private const int BacklogCountThreshold = 50;
    private const int BacklogAgeThresholdSeconds = 300;
    private const int MaximumEnrichmentDeferralSeconds = 1800;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CandidatePressureSpacing = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LeaseRenewal = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan HatvpBacklogContinuation = TimeSpan.FromHours(1);

    private sealed record Job(string Name,
        Func<List<SourceCheckObservation>, CancellationToken, Task<CheckResult>> Run, int CadenceDays = 1,
        bool CanWait = false);

    private sealed record CheckResult(string? Failure = null, SourceValidator? Validator = null, TimeSpan? FollowUpAfter = null)
    {
        public bool Succeeded => Failure is null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Sync:Enabled", true))
        {
            return;
        }

        var jobs = EnabledJobs().ToDictionary(job => job.Name);
        if (jobs.Count == 0) return;

        var forceSince = configuration.GetValue<bool>("Sync:RunOnStart") ? clock.GetUtcNow().ToString("O") : null;
        var running = new Dictionary<string, Task<bool>>();
        var prepared = false;
        var recordAges = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var (source, task) in running.Where(entry => entry.Value.IsCompleted).ToArray())
                {
                    await task;
                    running.Remove(source);
                    recordAges = true;
                }

                if (running.Count == Concurrency)
                {
                    await Task.WhenAny(running.Values);
                    continue;
                }

                try
                {
                    if (!prepared)
                    {
                        await PrepareSchedulesAsync(jobs.Values, updateExisting: true, stoppingToken);
                        prepared = true;
                    }

                    var backlog = await graph.GetOutboxBacklogAsync(stoppingToken);
                    var underPressure = backlog.Count >= BacklogCountThreshold ||
                        backlog.AgeSeconds >= BacklogAgeThresholdSeconds;
                    var candidateSpacing = underPressure ? CandidatePressureSpacing : TimeSpan.Zero;
                    if (underPressure && !running.Keys.Any(source => jobs[source].CanWait))
                    {
                        var deferred = jobs.Values.Where(job => job.CanWait).Select(job => job.Name).ToArray();
                        var oldest = await graph.ReadySourceSchedulesAsync(deferred, forceSince, 1, candidateSpacing, stoppingToken,
                            overdueSeconds: MaximumEnrichmentDeferralSeconds);
                        foreach (var source in oldest)
                            running.Add(source, RunJobAsync(jobs[source], forceSince, stoppingToken));
                    }
                    var available = jobs.Values.Where(job => !running.ContainsKey(job.Name) && (!underPressure || !job.CanWait))
                        .Select(job => job.Name).ToArray();
                    if (running.Count < Concurrency)
                    {
                        var ready = await graph.ReadySourceSchedulesAsync(available,
                            forceSince, Concurrency - running.Count, candidateSpacing, stoppingToken);
                        foreach (var source in ready)
                            running.Add(source, RunJobAsync(jobs[source], forceSince, stoppingToken, candidateSpacing));
                    }

                    if (recordAges && running.Count == 0)
                    {
                        await RecordSourceAgesAsync(stoppingToken);
                        recordAges = false;
                    }
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Lecture des échéances de synchronisation interrompue");
                }

                if (running.Count < Concurrency)
                    await Task.Delay(PollInterval, clock, stoppingToken);
            }
        }
        finally
        {
            await Task.WhenAll(running.Values);
        }
    }

    public async Task<bool> RunOnceAsync(CancellationToken token)
    {
        var forceSince = clock.GetUtcNow().ToString("O");
        var jobs = EnabledJobs();
        await PrepareSchedulesAsync(jobs, updateExisting: false, token);
        var failures = 0;
        await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = token },
            async (job, cancellationToken) =>
            {
                if (!await RunJobAsync(job, forceSince, cancellationToken))
                    Interlocked.Increment(ref failures);
            });

        await RecordSourceAgesAsync(token);
        return failures == 0;
    }

    private Job[] EnabledJobs()
    {
        Job[] jobs =
        [
            new("dila", async (_, ct) => await ProbeAsync("dila", DilaConnector.ExportUrl,
                services.GetRequiredService<DilaImport>().RunAsync, ct,
                force: !await graph.HasAcceptedSnapshotAsync(DilaConnector.Source, ct, ":v" + DilaImport.MappingVersion))),
            new("hatvp", async (_, ct) => await ProbeAsync(HatvpConnector.Source, HatvpConnector.ExportUrl,
                services.GetRequiredService<HatvpImport>().RunAsync, ct,
                force: !await graph.HasAcceptedSnapshotAsync(HatvpConnector.Source, ct, ":v" + HatvpImport.MappingVersion))),
            new("jorf", (_, ct) => ImportResultAsync(RefreshJorfAsync(ct))),
            new("jorf-history", (_, ct) => ImportResultAsync(RefreshJorfHistoryAsync(ct)), CadenceDays: 7, CanWait: true),
            new("lobbying", (_, ct) => RefreshSnapshotAsync(LobbyingConnector.Source, LobbyingConnector.ExportUrl,
                services.GetRequiredService<LobbyingImport>().RunAsync, ct)),
            new("assemblee", RefreshAssemblyAsync),
            new(AssembleeConnector.ArchiveSource, async (_, ct) => await ProbeAsync(
                AssembleeConnector.ArchiveSource, AssembleeConnector.ArchiveUrl,
                services.GetRequiredService<AssembleeImport>().RunArchiveAsync, ct,
                force: !await graph.HasAcceptedSnapshotAsync(AssembleeConnector.ArchiveSource, ct, AssembleeImport.ArchiveDocumentSuffix)),
                CadenceDays: 7, CanWait: true),
            new("senat", RefreshSenateAsync),
            new(SenatAgasConnector.Source, async (_, ct) =>
            {
                if (await graph.CurrentParliamentActorsAsync(SenatConnector.Source, ct) is null)
                    return new CheckResult("awaiting_reference");

                return await ImportResultAsync(services.GetRequiredService<SenatAgasImport>().RunAsync(ct));
            }, CanWait: true),
            new("decp", (_, ct) => ImportResultAsync(RefreshDecpAsync(ct))),
            new("ethics", async (_, ct) => await ProbeAsync("ethics", EthicsConnector.CatalogueUrl,
                cancellation => services.GetRequiredService<PreventionImport>().RunAsync("ethics", cancellation), ct,
                force: await graph.NeedsPreventionSnapshotBootstrapAsync("ethics", ct))),
            new("recusals", (_, ct) => ImportResultAsync(services.GetRequiredService<PreventionImport>().RunAsync("recusals", ct))),
            new(PreventionImport.ArchiveSource, (_, ct) => ImportResultAsync(RefreshRecusalArchiveAsync(ct)),
                CadenceDays: 7, CanWait: true),
            new("biographies", (_, ct) => ImportResultAsync(services.GetRequiredService<BiographyImport>().RunAsync(
                Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath), ct)), CadenceDays: 30, CanWait: true),
            new(EcologieBiographyConnector.Source, (_, ct) => ImportResultAsync(
                services.GetRequiredService<BiographyImport>().RunEcologieAsync(ct)), CadenceDays: 7, CanWait: true),
            new(BercyBiographyConnector.Source, (_, ct) => ImportResultAsync(
                services.GetRequiredService<BiographyImport>().RunBercyAsync(ct)), CadenceDays: 7, CanWait: true),
            new(WikidataConnector.Source, (_, ct) => ImportResultAsync(services.GetRequiredService<WikidataImport>().RunAsync(ct)),
                CadenceDays: 7, CanWait: true),
            new(EntrepriseConnector.Source, RefreshCompaniesAsync, CanWait: true),
            new(HatvpMunicipalRegistryConnector.Source, async (_, ct) =>
            {
                var more = await services.GetRequiredService<HatvpMunicipalRegistryWorker>().RunAsync(ct);
                return new CheckResult(FollowUpAfter: more ? TimeSpan.FromMinutes(15) : null);
            }, CanWait: true),
            new(GraphStore.HatvpBodaccSource, async (_, ct) =>
            {
                var limit = Math.Clamp(configuration.GetValue("Sync:HatvpBodaccBatchSize", HatvpBodaccWorker.BatchLimit),
                    1, HatvpBodaccWorker.BatchLimit);
                var ready = await services.GetRequiredService<HatvpBodaccWorker>().RunAsync(limit, ct);
                return new CheckResult(FollowUpAfter: ready > 0 ? TimeSpan.FromHours(1) : null);
            }, CanWait: true),
            new(GraphStore.HatvpParliamentProofSource, async (_, ct) =>
            {
                var limit = Math.Clamp(configuration.GetValue("Sync:HatvpParliamentBatchSize", HatvpParliamentProofWorker.BatchLimit),
                    1, HatvpParliamentProofWorker.BatchLimit);
                var batches = Math.Clamp(configuration.GetValue("Sync:HatvpParliamentBatchesPerRun", 2),
                    1, HatvpParliamentProofWorker.MaxBatches);
                var result = await services.GetRequiredService<HatvpParliamentProofWorker>().RunAsync(limit, batches, ct);
                await services.GetRequiredService<IdentityReconciler>().ReconcileHatvpAsync(ct);
                return result.Deferred
                    ? new CheckResult("provider_deferred")
                    : new CheckResult(FollowUpAfter: result.Ready > 0 ? HatvpBacklogContinuation : null);
            }, CanWait: true),
            new("identity", async (_, ct) =>
            {
                await services.GetRequiredService<IdentityReconciler>().RunAsync(ct);
                return new CheckResult();
            }, CanWait: true),
            new(GraphStore.IdentityCandidateSchedule, (_, ct) => ReviewIdentityCandidatesAsync(ct)),
            new("quality", async (_, ct) =>
            {
                await services.GetRequiredService<QualityChecks>().RunAsync(ct);
                return new CheckResult();
            })
        ];
        var biographiesEnabled = configuration.GetValue("Sync:Sources:biographies", true);
        var hatvpParliamentEnabled = configuration.GetValue("Sync:Sources:hatvp", true) &&
            (configuration.GetValue("Sync:Sources:senat", true) || configuration.GetValue("Sync:Sources:assemblee", true));
        var senatAgasEnabled = configuration.GetValue<bool>(SenatAgasConnector.EnabledKey);
        var wikidataEnabled = configuration.GetValue<bool>(WikidataConnector.EnabledKey);
        return jobs.Where(job => job.Name != SenatAgasConnector.Source || senatAgasEnabled)
            .Where(job => job.Name != WikidataConnector.Source || wikidataEnabled)
            .Where(job => configuration.GetValue($"Sync:Sources:{job.Name}", job.Name switch
            {
                WikidataConnector.Source or EcologieBiographyConnector.Source or BercyBiographyConnector.Source => biographiesEnabled,
                GraphStore.HatvpParliamentProofSource => hatvpParliamentEnabled,
                GraphStore.HatvpBodaccSource or HatvpMunicipalRegistryConnector.Source => configuration.GetValue("Sync:Sources:hatvp", true),
                "identity" => hatvpParliamentEnabled || (biographiesEnabled && configuration.GetValue("Sync:Sources:senat", true)) ||
                    (configuration.GetValue("Sync:Sources:dila", true) && configuration.GetValue("Sync:Sources:jorf", true)),
                "jorf-history" => configuration.GetValue("Sync:Sources:jorf", true),
                AssembleeConnector.ArchiveSource => configuration.GetValue("Sync:Sources:assemblee", true),
                PreventionImport.ArchiveSource => configuration.GetValue("Sync:Sources:recusals", true),
                _ => true
            })).ToArray();
    }

    private Task PrepareSchedulesAsync(IEnumerable<Job> jobs, bool updateExisting, CancellationToken token) =>
        graph.PrepareSourceSchedulesAsync(jobs.ToDictionary(job => job.Name,
                job => Math.Max(1, configuration.GetValue($"Sync:CadenceDays:{job.Name}", job.CadenceDays))),
            Math.Clamp(configuration.GetValue("Sync:HourUtc", 5), 0, 23), updateExisting, token);

    private async Task<CheckResult> ReviewIdentityCandidatesAsync(CancellationToken token, bool underPressure = false)
    {
        await graph.RecordIdentityCandidatesAsync(clock.GetUtcNow().ToString("O"), token, maxBatches: underPressure ? 1 : 4);
        return new CheckResult();
    }

    private async Task<bool> RunJobAsync(Job job, string? forceSince, CancellationToken token, TimeSpan candidateSpacing = default)
    {
        SourceScheduleClaim? claim = null;
        try
        {
            claim = await graph.ClaimSourceScheduleAsync(job.Name, forceSince, LeaseDuration, candidateSpacing, token);
            if (claim is null)
            {
                logger.LogDebug("Contrôle {Source} déjà réservé ou effectué", job.Name);
                return true;
            }

            var observations = new List<SourceCheckObservation>();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(token);
            var renewal = RenewLeaseAsync(claim, attempt, heartbeat.Token);
            CheckResult result;
            try
            {
                result = await CheckAsync(job.Name, ct => job.Name == GraphStore.IdentityCandidateSchedule && candidateSpacing > TimeSpan.Zero
                    ? ReviewIdentityCandidatesAsync(ct, underPressure: true)
                    : job.Run(observations, ct), attempt.Token);
            }
            catch (HatvpRateLimitedException exception)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await graph.StoreSourceRetryAfterAsync(claim, exception.RetryAfter, timeout.Token);
                result = new CheckResult("rate_limited");
            }
            catch (EntrepriseRetryAfterException exception)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await graph.StoreSourceRetryAfterAsync(claim, exception.Delay, timeout.Token);
                var failure = exception.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => "rate_limited",
                    HttpStatusCode.RequestTimeout => "timeout",
                    _ => "provider_unavailable"
                };
                logger.LogWarning("Synchronisation {Source} différée par le fournisseur ({Failure}, attente {Delay})",
                    job.Name, failure, exception.Delay);
                result = new CheckResult(failure);
            }
            finally
            {
                await heartbeat.CancelAsync();
                await renewal;
            }

            attempt.Token.ThrowIfCancellationRequested();
            observations.Add(new SourceCheckObservation(job.Name, result.Succeeded, result.Validator));
            if (!await graph.CompleteSourceScheduleAsync(claim, result.Failure, observations, token, result.FollowUpAfter))
            {
                logger.LogWarning("Bail expiré pour le contrôle {Source}", job.Name);
                return false;
            }

            foreach (var observation in observations)
            {
                if (observation.Source.StartsWith("entreprises:", StringComparison.Ordinal))
                    continue;

                Telemetry.SourceChecks.Add(1, new TagList
                {
                    { "source", observation.Source }, { "status", observation.Succeeded ? "checked" : "failed" }
                });
            }
            return result.Succeeded;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (claim is not null)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await graph.CompleteSourceScheduleAsync(claim, "interrupted", [], cleanup.Token);
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Libération du bail impossible pour le contrôle {Source}", job.Name);
                }
            }
            token.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogError(exception, "Planification du contrôle {Source} interrompue", job.Name);
            return false;
        }
    }

    private async Task RenewLeaseAsync(SourceScheduleClaim claim, CancellationTokenSource attempt, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(LeaseRenewal, clock, token);
                if (!await graph.RenewSourceScheduleAsync(claim, LeaseDuration, token))
                {
                    logger.LogWarning("Bail perdu pour le contrôle {Source}", claim.Source);
                    await attempt.CancelAsync();
                    return;
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Renouvellement du bail impossible pour le contrôle {Source}", claim.Source);
            await attempt.CancelAsync();
        }
    }

    private async Task RecordSourceAgesAsync(CancellationToken token)
    {
        foreach (var source in await graph.FreshnessAsync(token))
        {
            if (source.TryGetValue("lastSuccessfulAt", out var value) && value is string timestamp &&
                DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var successfulAt))
            {
                Telemetry.SourceAge.Record((clock.GetUtcNow() - successfulAt).TotalSeconds,
                    new KeyValuePair<string, object?>("source", source["source"]));
            }
        }
    }

    private async Task<CheckResult> CheckAsync(
        string source, Func<CancellationToken, Task<CheckResult>> run, CancellationToken token)
    {
        try
        {
            return await run(token);
        }
        catch (Exception exception) when (!token.IsCancellationRequested &&
            exception is not (HatvpRateLimitedException or EntrepriseRetryAfterException))
        {
            logger.LogError(exception, "Synchronisation {Source} interrompue", source);
            return new CheckResult(exception switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "rate_limited",
                HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => "provider_unavailable",
                HttpRequestException { StatusCode: not null } => "provider_http_error",
                HttpRequestException => "transport_error",
                OperationCanceledException or TimeoutException => "timeout",
                InvalidDataException => "invalid_data",
                _ => "unexpected_error"
            });
        }
    }

    private static async Task<CheckResult> ImportResultAsync(Task<bool> import) =>
        new(await import ? null : "import_failed");

    private async Task<CheckResult> RefreshSnapshotAsync(string source, string url,
        Func<CancellationToken, Task<bool>> import, CancellationToken token) =>
        await graph.NeedsSnapshotBootstrapAsync(source, token)
            ? await ImportResultAsync(import(token))
            : await ProbeAsync(source, url, import, token);

    private async Task<CheckResult> RefreshAssemblyAsync(List<SourceCheckObservation> observations, CancellationToken token)
    {
        var actors = await ProbeAsync(AssembleeConnector.Source, AssembleeConnector.ExportUrl,
            services.GetRequiredService<AssembleeImport>().RunAsync, token,
            force: !await graph.HasAcceptedSnapshotAsync(AssembleeConnector.Source, token, AssembleeImport.MandateDocumentSuffix));
        if (!actors.Succeeded) return actors;

        var actorDocumentId = await graph.CurrentParliamentActorsAsync(AssembleeConnector.Source, token);
        if (actorDocumentId is null) return actors with { Failure = "actor_projection_pending" };

        var votes = await RefreshDependentAsync(AssembleeVotes.Source, actorDocumentId, AssembleeConnector.VotesUrl,
            ct => services.GetRequiredService<ParliamentVotesImport>().RunAsync(AssembleeVotes.Source,
                AssembleeConnector.Source, services.GetRequiredService<AssembleeVotes>().ReadAsync(ct), ct), observations, token);
        var amendments = await RefreshDependentAsync(AmendmentsConnector.AssembleeSource, actorDocumentId,
            AmendmentsConnector.AssembleeUrl, ct => services.GetRequiredService<AmendmentsImport>()
                .RunAsync(AmendmentsConnector.AssembleeSource, ct), observations, token);
        return votes && amendments ? actors : actors with { Failure = "dependent_failed" };
    }

    private async Task<CheckResult> RefreshSenateAsync(List<SourceCheckObservation> observations, CancellationToken token)
    {
        var actors = await ProbeAsync(SenatConnector.Source, SenatConnector.ExportUrl,
            services.GetRequiredService<SenatImport>().RunAsync, token,
            force: !await graph.HasAcceptedSnapshotAsync(SenatConnector.Source, token));
        if (!actors.Succeeded) return actors;

        var actorDocumentId = await graph.CurrentParliamentActorsAsync(SenatConnector.Source, token);
        if (actorDocumentId is null) return actors with { Failure = "actor_projection_pending" };

        var votes = await RefreshDependentAsync(SenatVotes.Source, actorDocumentId, SenatConnector.VotesUrl,
            ct => services.GetRequiredService<ParliamentVotesImport>().RunAsync(SenatVotes.Source,
                SenatConnector.Source, services.GetRequiredService<SenatVotes>().ReadAsync(ct), ct), observations, token);
        var amendments = await RefreshDependentAsync(AmendmentsConnector.SenatSource, actorDocumentId,
            AmendmentsConnector.SenatUrl, ct => services.GetRequiredService<AmendmentsImport>()
                .RunAsync(AmendmentsConnector.SenatSource, ct), observations, token);
        return votes && amendments ? actors : actors with { Failure = "dependent_failed" };
    }

    private async Task<bool> RefreshDependentAsync(string source, string actorDocumentId, string url,
        Func<CancellationToken, Task<bool>> import, List<SourceCheckObservation> observations, CancellationToken token)
    {
        var result = await CheckAsync(source, async ct =>
        {
            var bound = await graph.IsAcceptedSnapshotBoundToActorsAsync(source, actorDocumentId, ct);
            return await ProbeAsync(source, url, import, ct, force: !bound);
        }, token);
        observations.Add(new SourceCheckObservation(source, result.Succeeded, result.Validator));
        return result.Succeeded;
    }

    private async Task<bool> RefreshDecpAsync(CancellationToken token)
    {
        await graph.MigrateLegacyPublicationEventsAsync(DecpConnector.Source, clock.GetUtcNow().ToString("O"), token);
        var followed = await graph.FollowedDecpFilenamesAsync(token);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var editions = await services.GetRequiredService<DecpConnector>().ReadEditionsAsync(today, followed, token);
        var importer = services.GetRequiredService<DecpImport>();
        var success = true;
        foreach (var edition in editions)
        {
            var latest = await graph.GetLatestDecpPublicationAsync($"decp-{edition.Month}.json", token);
            if (edition.PublishedAt is not null && latest is { IdentifiersValidated: true } &&
                latest.Url == edition.Url && latest.PublishedAt == edition.PublishedAt)
            {
                continue;
            }

            success &= await importer.RunAsync(edition.Month, token);
        }
        return success;
    }

    private async Task<bool> RefreshJorfAsync(CancellationToken token)
    {
        await graph.MigrateLegacyPublicationEventsAsync(JorfConnector.Source, clock.GetUtcNow().ToString("O"), token);
        var connector = services.GetRequiredService<JorfCatalogueReader>();
        var import = services.GetRequiredService<JorfImport>();
        var catalogue = await connector.ReadAsync(token);
        var filenames = await graph.AcceptedJorfFilenamesAsync(token);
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

    private async Task<bool> RefreshRecusalArchiveAsync(CancellationToken token)
    {
        var catalogue = await services.GetRequiredService<JorfCatalogueReader>().ReadAsync(token);
        return await graph.HasAcceptedRecusalArchiveAsync(catalogue.LatestStock, token)
            || await services.GetRequiredService<PreventionImport>().RunAsync(PreventionImport.ArchiveSource, token);
    }

    private async Task<bool> RefreshJorfHistoryAsync(CancellationToken token)
    {
        if (!await graph.HasJorfStockAsync(token)) return false;

        var catalogue = await services.GetRequiredService<JorfCatalogueReader>().ReadAsync(token);
        var coverage = await graph.JorfStockCoverageAsync(token, includeAccepted: true);
        if (coverage.Any(window => window.CoverageStart == new DateOnly(1990, 1, 1) &&
            window.CoverageEnd == window.ArchiveDate && window.Filename == catalogue.LatestStock &&
            window.ExtractionVersion == JorfConnector.ExtractionVersion))
        {
            return true;
        }

        var year = catalogue.LatestStock.AsSpan("Freemium_jorf_global_".Length, 4);
        return await services.GetRequiredService<JorfImport>().RunAsync($"stock:1990-{year}", token);
    }

    private async Task<CheckResult> RefreshCompaniesAsync(List<SourceCheckObservation> observations, CancellationToken token)
    {
        var importer = services.GetRequiredService<EntrepriseImport>();
        var success = true;
        var limit = Math.Clamp(configuration.GetValue("Sync:CompanyBatchSize", 100), 1, 100);
        foreach (var siren in await graph.SirensToRefreshAsync(limit, token))
        {
            var attemptedAt = clock.GetUtcNow();
            if (!await importer.CheckAsync(siren, token))
            {
                success = false;
                observations.Add(new SourceCheckObservation("entreprises:" + siren, false, null, attemptedAt));
            }
        }

        var connector = services.GetRequiredService<EntrepriseConnector>();
        var employerBatch = Math.Clamp(configuration.GetValue("Sync:EmployerCandidateBatchSize", 96), 1, 96);
        var maxBatches = Math.Clamp(configuration.GetValue("Sync:EmployerCandidateBatchesPerRun", 2), 1, 4);
        using var candidateSearch = Telemetry.Activities.StartActivity("organization.resolve");
        var checkedNames = 0;
        var checkedFromGraph = 0;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var stageId = Guid.NewGuid().ToString("N");
            var graphReferences = await graph.ReadEmployerCandidateReferencesAsync(token);
            var dueNames = await graph.EmployerNamesToCheckAsync(graphReferences, employerBatch, stageId, clock.GetUtcNow().ToString("O"), token);
            foreach (var (key, name) in dueNames)
            {
                var result = await graph.RecordEmployerCandidatesAsync(key, stageId, null, [], clock.GetUtcNow().ToString("O"), token);
                var fromGraph = result is { RequiresRegistry: false };
                if (result is { RequiresRegistry: true })
                {
                    var page = await connector.FindCorporateCandidatesAsync(name, token);
                    result = await graph.RecordEmployerCandidatesAsync(key, stageId, page.Url, page.Sirens, clock.GetUtcNow().ToString("O"), token);
                }
                if (result?.Status is not { } outcome)
                    throw new InvalidOperationException("Le lot de candidats employeurs a été remplacé avant son enregistrement.");
                checkedNames++;
                if (fromGraph)
                    checkedFromGraph++;
                Telemetry.EmployerSearches.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
            }

            if (dueNames.Length < employerBatch)
                break;
        }
        var ready = checkedNames > 0 ? await graph.CountDueEmployerNamesAsync(
            await graph.ReadEmployerCandidateReferencesAsync(token), clock.GetUtcNow().ToString("O"), token) : 0;
        var continuation = success && ready > 0
            ? TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Sync:EmployerCandidateContinuationMinutes", 60), 1, 1_440))
            : (TimeSpan?)null;

        Telemetry.EmployerBacklog.Record(ready);
        candidateSearch?.SetTag("organization.candidate.searches", checkedNames);
        candidateSearch?.SetTag("organization.candidate.ready", ready);
        logger.LogInformation("Recherche employeurs : {Checked} groupes vérifiés, dont {FromGraph} depuis le graphe, {Ready} prêts, reprise anticipée {FollowUp}",
            checkedNames, checkedFromGraph, ready, continuation);
        return new CheckResult(success ? null : "import_failed", FollowUpAfter: continuation);
    }

    private async Task<CheckResult> ProbeAsync(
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
            return new CheckResult();
        }
        if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return await ImportResultAsync(import(token));
        }

        response.EnsureSuccessStatusCode();
        var current = new SourceValidator(response.Headers.ETag?.ToString(),
            response.Content.Headers.LastModified?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        if ((current.Etag is not null || current.LastModified is not null) && current == previous)
        {
            return new CheckResult();
        }

        var result = await ImportResultAsync(import(token));
        return result.Succeeded ? result with { Validator = current } : result;
    }
}
