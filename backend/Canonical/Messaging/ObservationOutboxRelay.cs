using System.Diagnostics;
using MassTransit;
using Npgsql;

namespace Demotrack.Canonical.Messaging;

internal sealed class ObservationOutboxRelay(
    PostgreSqlOutbox outbox, IBus bus, NpgsqlDataSource dataSource, ILogger<ObservationOutboxRelay> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SettlementTimeout = TimeSpan.FromSeconds(5);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(DispatchAsync(stoppingToken), FollowupsAsync(stoppingToken));

    private async Task FollowupsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (await RegistryFollowup.RunNextAsync(dataSource, logger, token))
                    continue;
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                logger.LogError("Suivi du registre interrompu ({ExceptionType})", exception.GetType().Name);
            }
            await Task.Delay(PollInterval, token);
        }
    }

    private async Task DispatchAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var claim = await outbox.ClaimAsync(stoppingToken);
                if (claim is not null)
                {
                    if (claim.LeaseToken is null)
                        logger.LogError("Événement {EventId} en échec définitif après expiration du bail", claim.EventId);
                    else
                        await DeliverAsync(claim, stoppingToken);
                    continue;
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Cycle de l’outbox PostgreSQL interrompu ({ExceptionType})", exception.GetType().Name);
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task DeliverAsync(OutboxClaim claim, CancellationToken stoppingToken)
    {
        using var activity = Telemetry.Activities.StartActivity("observation.outbox.publish", ActivityKind.Producer);
        activity?.SetTag("messaging.message.id", claim.EventId);
        activity?.SetTag("outbox.attempt", claim.Attempts);

        string? failure;
        try
        {
            failure = await PublishAsync(claim, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            using var release = new CancellationTokenSource(SettlementTimeout);
            try
            {
                await outbox.ReleaseAsync(claim, release.Token);
            }
            catch (Exception exception)
            {
                logger.LogWarning("Reprise au terme du bail pour l’événement {EventId} ({ExceptionType})",
                    claim.EventId, exception.GetType().Name);
            }
            return;
        }

        using var settlement = new CancellationTokenSource(SettlementTimeout);
        var status = await outbox.SettleAsync(claim, failure, retryable: failure != "unsupported_event", settlement.Token);
        activity?.SetTag("outbox.status", status ?? "lease_lost");
        if (failure is not null)
            activity?.SetStatus(ActivityStatusCode.Error, failure);

        switch (status)
        {
            case null:
                logger.LogWarning("Bail expiré ou repris pour l’événement {EventId}", claim.EventId);
                break;
            case "pending":
                logger.LogWarning("Nouvelle tentative prévue pour l’événement {EventId} après {Failure} (tentative {Attempt})",
                    claim.EventId, failure, claim.Attempts);
                break;
            case "failed":
                logger.LogError("Événement {EventId} en échec définitif après {Failure} (tentative {Attempt})",
                    claim.EventId, failure, claim.Attempts);
                break;
        }
    }

    private async Task<string?> PublishAsync(OutboxClaim claim, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        if (claim.EventType != ObservationBatchAccepted.EventType || claim.ContractVersion != ObservationBatchAccepted.CurrentVersion)
            return "unsupported_event";

        var message = new ObservationBatchAccepted(claim.EventId, claim.ImportId, claim.Source, claim.Revision, claim.ContractVersion);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(PublishTimeout);
        try
        {
            await bus.Publish(message, context =>
            {
                context.MessageId = message.EventId;
                context.CorrelationId = message.ImportId;
                context.Headers.Set(ObservationBatchAccepted.GenerationHeader, claim.ProjectionGeneration);
                context.Durable = true;
                context.Mandatory = true;
            }, timeout.Token);
            return null;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return "publish_timeout";
        }
        catch (MessageReturnedException)
        {
            return "unroutable";
        }
        catch (Exception exception)
        {
            logger.LogWarning("Publication de l’événement {EventId} interrompue ({ExceptionType})",
                claim.EventId, exception.GetType().Name);
            return "publish_failed";
        }
    }
}
