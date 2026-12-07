using System.Diagnostics;
using System.Diagnostics.Metrics;
using Demotrack.Graph;
using MassTransit;

namespace Demotrack.Events;

internal sealed class OutboxRelay(GraphStore graph, IBus bus, IConfiguration configuration, ILogger<OutboxRelay> logger)
    : BackgroundService
{
    private const int MaxAttempts = 8;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BacklogInterval = TimeSpan.FromSeconds(30);
    private static readonly Meter Meter = new(Telemetry.Name);
    private static readonly Counter<long> Results = Meter.CreateCounter<long>("demotrack.outbox.results");
    private static readonly Gauge<long> BacklogCount = Meter.CreateGauge<long>("demotrack.outbox.backlog", "{message}");
    private static readonly Gauge<long> BacklogAge = Meter.CreateGauge<long>("demotrack.outbox.backlog.age", "s");
    private readonly int[] projectionGraceSeconds = GracePeriods(configuration);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long? sampledAt = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (sampledAt is null || Stopwatch.GetElapsedTime(sampledAt.Value) >= BacklogInterval)
                {
                    sampledAt = Stopwatch.GetTimestamp();
                    await RecoverProjectionsAsync(stoppingToken);
                    var (count, age) = await graph.GetOutboxBacklogAsync(stoppingToken);
                    BacklogCount.Record(count);
                    BacklogAge.Record(Math.Max(0, age));
                }

                var reservation = await graph.ClaimOutboxAsync(MaxAttempts, Lease, stoppingToken);
                if (reservation is not null)
                {
                    await DeliverAsync(reservation, stoppingToken);
                    continue;
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                Count("graph_error");
                logger.LogError("Cycle de l’outbox interrompu par Neo4j ({ExceptionType})", exception.GetType().Name);
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task RecoverProjectionsAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("projection.reconcile");
        var recoveries = await graph.ReconcileUnprojectedOutboxAsync(projectionGraceSeconds, token);
        foreach (var recovery in recoveries)
        {
            Count(recovery.Outcome);
            if (recovery.Outcome == "projection_dead_letter")
            {
                logger.LogError("Projection de l’événement {EventId} en échec définitif sans reçu", recovery.EventId);
            }
            else if (recovery.Outcome == "projection_awaiting_delivery")
            {
                logger.LogWarning("Republications épuisées pour l’événement {EventId} en attente de livraison",
                    recovery.EventId);
            }
            else
            {
                logger.LogWarning("Projection de l’événement {EventId} remise en file faute de reçu", recovery.EventId);
            }
        }
        activity?.SetTag("projection.candidates", recoveries.Count);
    }

    private static int[] GracePeriods(IConfiguration configuration)
    {
        var initialGrace = configuration.GetValue("ProjectionRecovery:GraceSeconds", 900);
        ArgumentOutOfRangeException.ThrowIfLessThan(initialGrace, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initialGrace, 86400);
        return [initialGrace, initialGrace * 2, initialGrace * 4, initialGrace * 8];
    }

    private async Task DeliverAsync(OutboxReservation reservation, CancellationToken token)
    {
        if (reservation.DeadLettered)
        {
            Count("dead_letter");
            logger.LogError("Événement {EventId} placé en échec définitif après expiration du bail",
                reservation.EventId);
            return;
        }

        ActivityLink[]? links = ActivityContext.TryParse(reservation.TraceParent, reservation.TraceState, true, out var import)
            ? [new ActivityLink(import)] : null;
        using var activity = Telemetry.Activities.StartActivity("outbox.publish", ActivityKind.Producer,
            default(ActivityContext), links: links);
        activity?.SetTag("messaging.message.id", reservation.EventId);
        activity?.SetTag("outbox.attempt", reservation.Attempt);

        var failure = reservation switch
        {
            { Message: { } snapshot } => await PublishAsync(snapshot, reservation.EventId, token),
            { IdentityChange: { } identity } => await PublishAsync(identity, reservation.EventId, token),
            _ => "unsupported_event"
        };
        TimeSpan? retryDelay = null;
        if (failure is not null and not "unsupported_event" && reservation.Attempt < MaxAttempts)
        {
            var seconds = Math.Min(240, 5 * Math.Pow(2, reservation.Attempt - 1));
            retryDelay = TimeSpan.FromSeconds(seconds * (1 + Random.Shared.NextDouble() / 4));
        }

        if (failure is not null) activity?.SetStatus(ActivityStatusCode.Error, failure);
        if (!await graph.SettleOutboxAsync(reservation, failure, retryDelay, token))
        {
            Count("lease_lost");
            logger.LogWarning("Bail expiré ou repris pour l’événement {EventId}", reservation.EventId);
            return;
        }
        if (failure is null)
        {
            Count("published");
        }
        else if (retryDelay is { } delay)
        {
            Count("retry");
            logger.LogWarning("Nouvelle tentative pour l’événement {EventId} dans {DelaySeconds:F1} s après {Failure} (tentative {Attempt})",
                reservation.EventId, delay.TotalSeconds, failure, reservation.Attempt);
        }
        else
        {
            Count("dead_letter");
            logger.LogError("Événement {EventId} placé en échec définitif après {Failure} (tentative {Attempt})",
                reservation.EventId, failure, reservation.Attempt);
        }
    }

    private async Task<string?> PublishAsync<T>(T message, Guid eventId, CancellationToken token) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(PublishTimeout);
        try
        {
            await bus.Publish(message, context =>
            {
                context.MessageId = eventId;
                context.CorrelationId = eventId;
                context.Durable = true;
                context.Mandatory = true;
            }, timeout.Token);
            return null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return "publish_timeout";
        }
        catch (MessageReturnedException) when (!token.IsCancellationRequested)
        {
            return "unroutable";
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogWarning("Publication de l’événement {EventId} interrompue ({ExceptionType})",
                eventId, exception.GetType().Name);
            return "publish_failed";
        }
    }

    private static void Count(string result) => Results.Add(1, new KeyValuePair<string, object?>("result", result));
}
