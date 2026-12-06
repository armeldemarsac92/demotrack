using MassTransit;
using Demotrack.Workers;

namespace Demotrack.Events;

public sealed record SourceSnapshotValidated(Guid EventId, string Source, string SourceDocumentId, long AggregateSequence);
public sealed record PersonIdentityChange(Guid EventId, string CanonicalId, long AggregateSequence);

public static class EventDelivery
{
    public static IServiceCollection AddEventDelivery<TConsumer>(this IServiceCollection services, IConfiguration configuration)
        where TConsumer : class, IConsumer<SourceSnapshotValidated>
    {
        var rabbitMq = configuration.GetSection("RabbitMq");
        services.Configure<MassTransitHostOptions>(options => options.WaitUntilStarted = false);
        services.AddMassTransit(registration =>
        {
            registration.DisableUsageTelemetry();
            registration.AddConsumer<TConsumer>();
            registration.AddConsumer<IdentityProjectionConsumer>();
            registration.UsingRabbitMq((context, bus) =>
            {
                bus.Host(rabbitMq["Host"] ?? "localhost", rabbitMq.GetValue<ushort>("Port", 5672),
                    rabbitMq["VirtualHost"] ?? "/", host =>
                    {
                        if (rabbitMq["Username"] is { Length: > 0 } username) host.Username(username);
                        if (rabbitMq["Password"] is { Length: > 0 } password) host.Password(password);
                        host.PublisherConfirmation = true;
                    });
                bus.Message<SourceSnapshotValidated>(message => message.SetEntityName("demotrack.source-snapshot-validated.v1"));
                bus.Message<PersonIdentityChange>(message => message.SetEntityName("demotrack.person-identity-change.v1"));
                bus.Publish<SourceSnapshotValidated>(exchange =>
                {
                    exchange.Durable = true;
                    exchange.AutoDelete = false;
                });
                bus.ReceiveEndpoint("demotrack.source-projection.v1", endpoint =>
                {
                    endpoint.Durable = true;
                    endpoint.AutoDelete = false;
                    endpoint.PrefetchCount = 4;
                    endpoint.ConcurrentMessageLimit = 1;
                    endpoint.UseMessageRetry(retry => retry.Interval(2, TimeSpan.FromSeconds(1)));
                    endpoint.ConfigureConsumer<TConsumer>(context);
                });
                bus.ReceiveEndpoint("demotrack.identity-projection.v1", endpoint =>
                {
                    endpoint.PrefetchCount = 4;
                    endpoint.ConcurrentMessageLimit = 1;
                    endpoint.UseMessageRetry(retry => retry.Interval(2, TimeSpan.FromSeconds(1)));
                    endpoint.ConfigureConsumer<IdentityProjectionConsumer>(context);
                });
            });
        });
        services.AddHostedService<OutboxRelay>();
        return services;
    }
}
