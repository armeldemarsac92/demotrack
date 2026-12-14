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
        if (worker.Configuration.GetValue("Sync:Enabled", true) &&
            worker.Configuration.GetValue("Sync:Sources:entreprises", true))
        {
            worker.Services.AddSingleton(TimeProvider.System);
            worker.Services.AddHttpClient(EntrepriseConnector.Source, client =>
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)"))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
            worker.Services.AddSingleton<EntrepriseConnector>();
            worker.Services.AddHostedService<LegalUnitEnrichment>();
        }

        using var host = worker.Build();
        await host.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(CancellationToken.None);
        await host.RunAsync();
        return 0;
    }
}
