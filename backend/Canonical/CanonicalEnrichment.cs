using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record EnrichmentResult(string Outcome, TimeSpan? RecheckAfter = null, bool Retryable = false,
    string? Continuation = null)
{
    public override string ToString() =>
        $"{nameof(EnrichmentResult)} {{ Outcome = {Outcome}, RecheckAfter = {RecheckAfter}, Retryable = {Retryable} }}";
}

internal enum EnrichmentExecution
{
    Worker = 1,
    CommandLine
}

internal interface IEnrichmentProvider
{
    string Kind { get; }
    Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token);
}

internal sealed class LegalUnitEnrichment(CanonicalLegalUnits units, SnapshotStore snapshots) : IEnrichmentProvider
{
    public string Kind => EntrepriseConnector.Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var result = await units.CollectAsync(claim.RequestKey, token);
        if (result.Snapshot is { } snapshot && result.Details is { } details)
        {
            var stored = await snapshots.AcceptLegalUnitAsync(snapshot, details, token, claim);
            return stored.Outcome is "accepted" or "unchanged"
                ? new EnrichmentResult(result.Outcome, TimeSpan.FromDays(30))
                : new EnrichmentResult(stored.Outcome);
        }

        return result.Outcome switch
        {
            EntrepriseObservation.NoResult => new EnrichmentResult(result.Outcome, TimeSpan.FromDays(90)),
            "unattested" => new EnrichmentResult(result.Outcome, TimeSpan.FromDays(7)),
            _ => new EnrichmentResult(result.Outcome, Retryable: true)
        };
    }
}

internal sealed class BodaccMandateEnrichment(CanonicalBodaccMandates mandates, SnapshotStore snapshots) : IEnrichmentProvider
{
    public string Kind => CanonicalBodaccMandates.Source;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var result = await mandates.CollectAsync(claim.RequestKey, token);
        if (result.CorrectedNoticeIds is { Count: > 0 } corrected)
            await snapshots.RecordBodaccCorrectionsAsync(corrected, token);

        if (result.PositionObservationId is null)
            return new EnrichmentResult(result.Outcome);
        if (result.Outcome == "history-incomplete")
            return new EnrichmentResult(result.Outcome, Retryable: true);

        var stored = await snapshots.AcceptBodaccMandateAsync(claim, result, token);
        if (stored.Outcome == "superseded")
            return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));
        if (stored.Outcome is not ("accepted" or "unchanged"))
            return new EnrichmentResult(stored.Outcome);

        return result.Outcome switch
        {
            "confirmed" => new EnrichmentResult(result.Outcome, TimeSpan.FromDays(30)),
            "no-result" => new EnrichmentResult(result.Outcome, TimeSpan.FromDays(90)),
            _ => new EnrichmentResult(result.Outcome, Retryable: true)
        };
    }
}

internal sealed class CanonicalEnrichment(EnrichmentQueue queue, TimeProvider clock, ILogger<CanonicalEnrichment> logger)
{
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromSeconds(90);

    public async Task<string?> RunOneAsync(IEnrichmentProvider provider, EnrichmentExecution execution, CancellationToken token)
    {
        var providerKey = provider.Kind switch
        {
            SenateAffiliationEnrichment.Source => SenatConnector.Source,
            AssembleeAffiliationEnrichment.Source => AssembleeConnector.Source,
            _ => provider.Kind
        };
        var claim = await queue.ClaimAsync(provider.Kind, providerKey, token);
        if (claim is null)
            return null;
        claim = claim with { Execution = execution };

        using var activity = Telemetry.Activities.StartActivity("canonical.enrich");
        activity?.SetTag("source", provider.Kind);
        var started = Stopwatch.GetTimestamp();
        using var observationTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        observationTimeout.CancelAfter(ObservationTimeout);
        EnrichmentResult result;
        TimeSpan? providerDelay = null;
        try
        {
            result = await provider.ObserveAsync(claim, observationTimeout.Token);
        }
        catch (EntrepriseRetryAfterException error)
        {
            providerDelay = error.Delay;
            result = new EnrichmentResult("rate-limited", Retryable: true);
        }
        catch (BodaccRetryAfterException error)
        {
            providerDelay = error.Delay;
            result = new EnrichmentResult("rate-limited", Retryable: true);
        }
        catch (CollectionRateLimitedException error)
        {
            providerDelay = error.Delay;
            result = new EnrichmentResult("rate-limited", Retryable: true);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            providerDelay = TimeSpan.FromMinutes(1);
            result = new EnrichmentResult("rate-limited", Retryable: true);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is (OperationCanceledException or TimeoutException))
        {
            result = new EnrichmentResult("timeout", Retryable: true);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or JsonException)
        {
            result = new EnrichmentResult("provider-error", Retryable: true);
            Telemetry.ProviderErrors.Add(1, new KeyValuePair<string, object?>("source", provider.Kind));
            logger.LogWarning("Échec du contrôle documentaire {Source} ({ErrorType}).", provider.Kind, error.GetType().Name);
        }

        var next = result.RecheckAfter is { } interval ? clock.GetUtcNow() + interval : (DateTimeOffset?)null;
        var finished = await queue.FinishAsync(claim, result.Outcome, token, next, result.Retryable, providerDelay,
            result.Continuation);
        var outcome = finished ? result.Outcome : "superseded";
        activity?.SetTag("outcome", outcome);
        TagList tags = new() { { "source", provider.Kind }, { "outcome", outcome } };
        Telemetry.EvidenceChecks.Add(1, tags);
        Telemetry.EvidenceCheckDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        return outcome;
    }
}

internal sealed class CanonicalEnrichmentWorker(
    CanonicalEnrichment enrichment, IEnumerable<IEnrichmentProvider> providers,
    ILogger<CanonicalEnrichmentWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            foreach (var provider in providers)
            {
                try
                {
                    if (await enrichment.RunOneAsync(provider, EnrichmentExecution.Worker, stoppingToken) is not null)
                        processed = true;
                }
                catch (NpgsqlException error) when (error.IsTransient && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Enrichissement {Source} différé après un incident PostgreSQL ({ErrorType}).",
                        provider.Kind, error.GetType().Name);
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(processed ? 1 : 10), stoppingToken);
        }
    }
}
