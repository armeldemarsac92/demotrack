using System.Net;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalCollectionWorker(
    CanonicalCollectionOptions options, CollectionScheduleStore store, CanonicalImports imports, TimeProvider clock,
    ILogger<CanonicalCollectionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan LeaseGrace = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!await SeedAsync(stoppingToken))
                await Task.Delay(options.PollInterval, clock, stoppingToken);

            await Task.WhenAll(Enumerable.Range(0, options.Parallelism)
                .Select(_ => CollectAsync(stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> SeedAsync(CancellationToken token)
    {
        try
        {
            await store.SeedAsync(options.Schedules, token);
            return true;
        }
        catch (NpgsqlException error) when (error.IsTransient)
        {
            logger.LogWarning("La base des échéances de collecte est temporairement indisponible.");
            return false;
        }
    }

    private async Task CollectAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var lease = await store.ClaimAsync(options.Schedules, options.RunTimeout + LeaseGrace,
                    options.MaxPendingProjections, stoppingToken);
                if (lease is not null)
                {
                    await CollectOneAsync(lease, stoppingToken);
                    continue;
                }
            }
            catch (NpgsqlException error) when (error.IsTransient)
            {
                logger.LogWarning("La réservation des collectes est temporairement indisponible.");
            }

            await Task.Delay(options.PollInterval, clock, stoppingToken);
        }
    }

    private async Task CollectOneAsync(CollectionLease lease, CancellationToken stoppingToken)
    {
        using var activity = Telemetry.Activities.StartActivity("canonical.collection");
        activity?.SetTag("source", lease.Source);
        activity?.SetTag("attempt", lease.Attempts);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(options.RunTimeout);

        var completion = await RunImportAsync(lease, timeout.Token, stoppingToken);
        if (completion is null)
        {
            logger.LogWarning("Collecte {Source} abandonnée après la perte de son bail.", lease.Source);
            return;
        }

        // The import has finished or acknowledged cancellation. Keep its outcome even during host shutdown.
        using var saveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (!await store.CompleteAsync(lease, completion, saveTimeout.Token))
            {
                logger.LogWarning("L’issue de la collecte {Source} a été ignorée après expiration de son bail.", lease.Source);
                return;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or NpgsqlException { IsTransient: true })
        {
            logger.LogWarning("L’issue de la collecte {Source} est indisponible. Le bail expiré pourra être repris.", lease.Source);
            return;
        }

        activity?.SetTag("outcome", completion.Outcome);
        Telemetry.SourceChecks.Add(1, new KeyValuePair<string, object?>("source", lease.Source),
            new KeyValuePair<string, object?>("outcome", completion.Outcome));
        logger.LogInformation("Collecte {Source} terminée. Tentative {Attempt}, état {Outcome}, révision {Revision}.",
            lease.Source, lease.Attempts, completion.Outcome, completion.Revision);
    }

    private async Task<CollectionCompletion?> RunImportAsync(CollectionLease lease, CancellationToken token, CancellationToken stoppingToken)
    {
        try
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (lease.Attempts > options.MaxAttempts)
                return new CollectionCompletion("attempts-exhausted", null, null, null);

            var oldest = lease.ArchiveEnd.HasValue || lease.NeedsArchiveLead
                ? await store.OldestPendingAffiliationOpinionAsync(token) : null;
            var scheduledSelector = lease.Selector.StartsWith(ArchivedPublicationWindow.RetryPrefix, StringComparison.Ordinal)
                ? lease.Selector[ArchivedPublicationWindow.RetryPrefix.Length..] : lease.Selector;
            if (lease.NeedsArchiveLead)
            {
                var through = lease.Source == AssembleeHearingConnector.Source
                    ? CanonicalImports.ParseHearingPublicationWindow(scheduledSelector)?.Through
                    : CanonicalImports.ParsePublicationDateWindow(scheduledSelector)?.Through;
                if (oldest is not { } firstOpinion || !(through > firstOpinion))
                    return new CollectionCompletion("no-affiliation-lead", null, null, null);
            }

            var today = AssembleeHearingConnector.CivilDate(clock.GetUtcNow());
            int? limit = null;
            while (true)
            {
                var archive = lease.ArchiveEnd is { } archiveEnd
                    ? ArchivedPublicationWindow.Create(lease.Source, archiveEnd, oldest, limit) : null;
                if (lease.Selector == ArchivedPublicationWindow.ScheduleSelector && archive is null)
                {
                    var outcome = lease.ArchiveEnd is not { } lastDay ? "invalid-archive-cursor"
                        : oldest is not { } firstOpinion ? "no-affiliation-lead"
                        : lastDay > firstOpinion && ArchivedPublicationWindow.PrecedesCatalogue(lease.Source, lastDay)
                            ? "catalogue-boundary" : "archive-covered";
                    return new CollectionCompletion(outcome, null, null, null);
                }

                var recent = lease.Selector == "auto"
                    ? ArchivedPublicationWindow.Resume(lease.Source, today,
                        lease.RecentThrough ?? lease.RecentStart?.AddDays(-1), limit) : null;
                var selector = archive?.Selector ?? recent?.Selector ?? scheduledSelector;
                var days = archive?.Days ?? recent?.Days ?? 0;
                SnapshotResult result;
                try
                {
                    result = await imports.ImportAsync(lease.Source, selector, token, lease);
                }
                catch (HearingPublicationCapacityException) when (days > 1)
                {
                    limit = days / 2;
                    continue;
                }
                catch (HearingPublicationCapacityException error)
                {
                    logger.LogWarning("Collecte {Source} incomplète. {Reason}", lease.Source, error.Message);
                    var capacityRetry = RetryDelay(lease.Attempts);
                    var defer = (archive is not null || recent is not null) && capacityRetry is null;
                    return new CollectionCompletion(defer ? IncompletePublicationOutcome(archive) : "catalogue-capacity",
                        null, capacityRetry, null, NextArchiveEnd: defer ? archive?.NextArchiveEnd : null,
                        NextRecentThrough: defer ? recent?.Through : null, DeferredArchiveSelector: defer ? selector : null,
                        DeferredRecent: defer && recent is not null);
                }
                catch (HttpRequestException error) when (!stoppingToken.IsCancellationRequested
                    && lease.Attempts >= options.MaxAttempts && (archive is not null || recent is not null)
                    && error.StatusCode is null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError)
                {
                    logger.LogWarning("Collecte {Source} incomplète pour {Window}. Réponse fournisseur {Status}.",
                        lease.Source, selector, error.StatusCode);
                    return new CollectionCompletion(IncompletePublicationOutcome(archive), null, null, null,
                        NextArchiveEnd: archive?.NextArchiveEnd, NextRecentThrough: recent?.Through,
                        DeferredArchiveSelector: selector, DeferredRecent: recent is not null);
                }

                var retryable = (lease.Source, result.Outcome) switch
                {
                    (SenatHearingObservations.Source, "partial" or "transfer-pending") => true,
                    (FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source, "partial") => true,
                    (AssembleeHearingConnector.Source, "partial" or "invalid-edition" or "input-too-large") =>
                        CanonicalImports.ParseHearingPublicationWindow(selector).HasValue,
                    _ => false
                };
                var retry = result.Outcome is "catch-up" or "analysis-pending" ? options.PollInterval
                    : retryable ? RetryDelay(lease.Attempts) : null;
                var verified = result.Outcome is "accepted" or "unchanged" or "no-result" or "withdrawn" or "superseded"
                    || (lease.Source, result.Outcome) == (AssembleeHearingConnector.Source, "analysis-queued");
                var deferred = retryable && retry is null && (archive is not null || recent is not null);
                return new CollectionCompletion(deferred ? IncompletePublicationOutcome(archive) : result.Outcome,
                    result.Revision > 0 ? result.Revision : null, retry, null,
                    verified || deferred ? archive?.NextArchiveEnd : null, verified || deferred ? recent?.Through : null,
                    deferred ? selector : null, deferred && recent is not null);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return new CollectionCompletion("interrupted", null, TimeSpan.Zero, null);
        }
        catch (CollectionLeaseLostException)
        {
            return null;
        }
        catch (InvalidDataException) when (lease.Source is SenatHearingObservations.Source or FranceInvestStudiesConnector.Source
            or GroupeSosNewsConnector.Source)
        {
            return new CollectionCompletion("invalid-edition", null, RetryDelay(lease.Attempts), null);
        }
        catch (Exception error)
        {
            var completion = ClassifyFailure(error, lease.Attempts);
            HttpRequestError? transportError = error switch
            {
                HttpRequestException request => request.HttpRequestError,
                HttpIOException transport => transport.HttpRequestError,
                _ => null
            };
            logger.LogWarning("Collecte {Source}, tentative {Attempt}, état {Outcome}. Exception {ErrorType}, transport {TransportError}, HTTP {StatusCode}.",
                lease.Source, lease.Attempts, completion.Outcome, error.GetType().Name, transportError,
                (error as HttpRequestException)?.StatusCode);
            return completion;
        }
    }

    private static string IncompletePublicationOutcome(ArchivedPublicationWindow? archive) =>
        archive is null ? "publication-incomplete" : "archive-incomplete";

    private CollectionCompletion ClassifyFailure(Exception error, int attempts)
    {
        var retry = RetryDelay(attempts);

        if (error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests })
        {
            var cooldown = error switch
            {
                CollectionRateLimitedException limit => limit.Delay,
                HatvpRateLimitedException limit => limit.RetryAfter,
                _ => CollectionRateLimitHandler.DefaultDelay
            };
            return new CollectionCompletion("rate-limited", null, retry, cooldown);
        }

        return error switch
        {
            InvalidDataException => new CollectionCompletion("invalid-edition", null, null, null),
            OperationCanceledException or TimeoutException => new CollectionCompletion("timeout", null, retry, null),
            HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError }
                or NpgsqlException { IsTransient: true } or IOException => new CollectionCompletion("provider-retry", null, retry, null),
            HttpRequestException => new CollectionCompletion("provider-error", null, null, null),
            _ => new CollectionCompletion("error", null, null, null)
        };
    }

    private TimeSpan? RetryDelay(int attempts) => attempts < options.MaxAttempts
        ? TimeSpan.FromSeconds(Math.Min(3600, options.RetryInterval.TotalSeconds * Math.Pow(2, Math.Max(0, attempts - 1))))
        : null;
}
