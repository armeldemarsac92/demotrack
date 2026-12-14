using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using MassTransit;
using MassTransit.Middleware;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalWorker
{
    public static async Task<int> RunAsync()
    {
        var worker = Host.CreateApplicationBuilder();
        CanonicalHost.Configure(worker, "demotrack-canonical-worker", 8);

        var rabbitMq = worker.Configuration.GetSection("RabbitMq");
        var hostName = rabbitMq["Host"] ?? "localhost";
        var port = rabbitMq.GetValue<ushort>("Port", 5672);
        var username = rabbitMq["Username"] ?? "demotrack";
        var password = rabbitMq["Password"];
        if (string.IsNullOrWhiteSpace(hostName) || port == 0 || string.IsNullOrWhiteSpace(username))
            throw new InvalidOperationException("Vérifier RabbitMq__Host, RabbitMq__Port et RabbitMq__Username.");
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Configurer RabbitMq__Password.");

        worker.Services.AddSingleton<PostgreSqlOutbox>();
        worker.Services.AddSingleton<IdentityProjection>();
        worker.Services.AddMassTransit(transport =>
        {
            transport.DisableUsageTelemetry();
            transport.AddConsumer<ObservationBatchConsumer>();
            transport.UsingRabbitMq((context, rabbit) =>
            {
                rabbit.Host(hostName, port, "/", host =>
                {
                    host.Username(username);
                    host.Password(password);
                });
                rabbit.ReceiveEndpoint("demotrack-canonical-observations-v1", endpoint =>
                {
                    endpoint.PrefetchCount = 8;
                    endpoint.ConcurrentMessageLimit = 2;
                    endpoint.UseMessageRetry(retry =>
                    {
                        retry.Handle<NpgsqlException>(error => error.IsTransient);
                        retry.Interval(3, TimeSpan.FromSeconds(2));
                    });
                    endpoint.ConfigureError(error =>
                    {
                        error.UseFilter(new ObservationProjectionErrorFilter(
                            context.GetRequiredService<PostgreSqlOutbox>(),
                            context.GetRequiredService<ILogger<ObservationProjectionErrorFilter>>()));
                        error.UseFilter(new GenerateFaultFilter());
                        error.UseFilter(new ErrorTransportFilter());
                    });
                    endpoint.ConfigureConsumer<ObservationBatchConsumer>(context);
                });
            });
        });
        worker.Services.Configure<MassTransitHostOptions>(options => options.WaitUntilStarted = true);
        worker.Services.AddHostedService<ObservationOutboxRelay>();
        var syncEnabled = worker.Configuration.GetValue("Sync:Enabled", true);
        if (syncEnabled && worker.Configuration.GetValue("Sync:Sources:entreprises", true))
        {
            worker.Services.AddSingleton(TimeProvider.System);
            worker.Services.AddHttpClient(EntrepriseConnector.Source, client =>
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)"))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
            worker.Services.AddSingleton<EntrepriseConnector>();
            worker.Services.AddHostedService<LegalUnitEnrichment>();
        }
        if (syncEnabled && worker.Configuration.GetValue($"Sync:Sources:{DilaConnector.Source}", true))
        {
            DilaObservations.Register(worker.Services);
            worker.Services.AddHostedService<DilaCollection>();
        }

        using var host = worker.Build();
        await host.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(CancellationToken.None);
        await host.RunAsync();
        return 0;
    }

    private sealed class DilaCollection(NpgsqlDataSource dataSource, DilaObservations observations,
        TimeProvider clock, ILogger<DilaCollection> logger) : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromDays(1);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = RetryInterval;
                try
                {
                    delay = await CollectAsync(stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Collecte DILA interrompue ({ExceptionType})", error.GetType().Name);
                }
                await Task.Delay(delay, clock, stoppingToken);
            }
        }

        private async Task<TimeSpan> CollectAsync(CancellationToken token)
        {
            var current = await LatestEditionAsync(token);
            DateTimeOffset? modifiedSince = null;
            if (current is { Withdrawn: false } && current.Version.StartsWith(DilaObservations.MappingVersion, StringComparison.Ordinal))
            {
                var untilDue = current.AcceptedAt + Interval - clock.GetUtcNow().UtcDateTime;
                if (untilDue > TimeSpan.Zero)
                    return untilDue;

                if (current.ProviderUpdatedAt is { } updatedAt)
                    modifiedSince = new DateTimeOffset(updatedAt, TimeSpan.Zero);
            }

            var result = await observations.ImportAsync(token, modifiedSince);
            logger.LogInformation("Collecte DILA {Outcome}", result?.Outcome ?? "unchanged");
            return Interval;
        }

        private async Task<DilaEdition?> LatestEditionAsync(CancellationToken token)
        {
            await using var connection = await dataSource.OpenConnectionAsync(token);
            return await connection.QuerySingleOrDefaultAsync<DilaEdition>(new CommandDefinition("""
                SELECT document.version AS "Version", batch.accepted_at AS "AcceptedAt",
                       document.provider_updated_at AS "ProviderUpdatedAt",
                       EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id) AS "Withdrawn"
                FROM ingestion.batch AS batch
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE batch.source = @Source AND batch.publication_scope = ''
                ORDER BY batch.revision DESC LIMIT 1
                """, new { DilaConnector.Source }, cancellationToken: token));
        }

        private sealed record DilaEdition(string Version, DateTime AcceptedAt, DateTime? ProviderUpdatedAt, bool Withdrawn);
    }
}
