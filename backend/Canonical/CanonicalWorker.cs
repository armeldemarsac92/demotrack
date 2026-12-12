using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using MassTransit;
using MassTransit.Middleware;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalWorker
{
    public static async Task<int> RunAsync()
    {
        var worker = Host.CreateApplicationBuilder();
        CanonicalHost.Configure(worker, "demotrack-canonical-worker", maxPoolSize: 8);
        RegisterServices(worker);

        using var host = worker.Build();
        await host.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(CancellationToken.None);
        await host.Services.GetRequiredService<CanonicalMaintenance>().RecheckIdentityProofsAsync(CancellationToken.None);
        await host.Services.GetRequiredService<IdentityProjection>().PublishHatvpParliamentChecksAsync(
            null, CancellationToken.None, origin: "startup_recheck");
        await host.RunAsync();
        return 0;
    }

    private static void RegisterServices(HostApplicationBuilder worker)
    {
        worker.Services.AddSingleton<PostgreSqlOutbox>();
        worker.Services.AddSingleton<IdentityProjection>();
        worker.Services.AddSingleton<CanonicalMaintenance>();
        worker.Services.AddMassTransit(transport =>
        {
            transport.AddConsumer<ObservationBatchConsumer>();
            transport.UsingRabbitMq((context, rabbit) =>
            {
                rabbit.Host(worker.Configuration["RabbitMq:Host"] ?? "localhost",
                    worker.Configuration.GetValue("RabbitMq:Port", (ushort)5672), "/", host =>
                    {
                        host.Username(worker.Configuration["RabbitMq:Username"] ?? "demotrack");
                        host.Password(worker.Configuration["RabbitMq:Password"]
                            ?? throw new InvalidOperationException("Configurer RabbitMq__Password."));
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
        worker.Services.AddHostedService<IdentityEvidenceRecheckWorker>();
        CanonicalHost.RegisterEnrichment(worker.Services);
        if (worker.Configuration.GetValue("Canonical:Enrichment:Enabled", true))
        {
            worker.Services.AddHostedService<CanonicalEnrichmentWorker>();
            worker.Services.AddHostedService<JorfOpenAiBatchWorker>();
        }
        if (worker.Configuration.GetValue<bool>("Canonical:Collection:Enabled"))
        {
            CanonicalHost.RegisterImports(worker.Services, scheduled: true);
            worker.Services.AddSingleton(CanonicalCollectionOptions.Read(worker.Configuration));
            worker.Services.AddSingleton<CollectionScheduleStore>();
            worker.Services.AddHostedService<CanonicalCollectionWorker>();
        }
    }

    private sealed class ObservationBatchConsumer(IdentityProjection projection) : IConsumer<ObservationBatchAccepted>
    {
        public Task Consume(ConsumeContext<ObservationBatchAccepted> context)
        {
            var generation = context.Headers.Get<long>(ObservationProjectionErrorFilter.GenerationHeader);
            // Legacy deliveries still report errors against generation zero.
            context.ReceiveContext.GetOrAddPayload(() => new ObservationProjectionDelivery(
                context.Message, generation ?? 0, context.CancellationToken));
            return projection.ProjectAsync(context.Message, context.CancellationToken,
                deliveryGeneration: generation);
        }
    }
}
