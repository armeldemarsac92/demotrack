using System.Text.Json;
using System.Threading.RateLimiting;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using MassTransit;
using MassTransit.Logging;
using MassTransit.Middleware;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Demotrack.Canonical;

internal static class CanonicalHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        SqlMapper.AddTypeHandler(new PostgreSqlDateHandler());

        if (args is ["worker"])
        {
            var worker = Host.CreateApplicationBuilder();
            Configure(worker, "demotrack-canonical-worker", maxPoolSize: 8);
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
            RegisterEnrichment(worker.Services);
            if (worker.Configuration.GetValue("Canonical:Enrichment:Enabled", true))
                worker.Services.AddHostedService<CanonicalEnrichmentWorker>();
            if (worker.Configuration.GetValue<bool>("Canonical:Collection:Enabled"))
            {
                RegisterImports(worker.Services, scheduled: true);
                worker.Services.AddSingleton(CanonicalCollectionOptions.Read(worker.Configuration));
                worker.Services.AddSingleton<CollectionScheduleStore>();
                worker.Services.AddHostedService<CanonicalCollectionWorker>();
            }

            using var host = worker.Build();
            await host.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(CancellationToken.None);
            await host.Services.GetRequiredService<CanonicalMaintenance>().RecheckIdentityProofsAsync(CancellationToken.None);
            await host.Services.GetRequiredService<IdentityProjection>().PublishHatvpParliamentChecksAsync(
                null, CancellationToken.None, origin: "startup_recheck");
            await host.RunAsync();
            return 0;
        }

        if (args is not ([] or ["api"] or ["migrate"] or ["import", _]
            or ["import", JorfConnector.Source or DecpConnector.Source or EntrepriseConnector.Source or InpiConnector.Source
                or AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource or CanonicalHatvpParliamentIdentity.Source
                or AssembleeHearingConnector.Source or SenatHearingObservations.Source or FranceInvestStudiesConnector.Source
                or GroupeSosNewsConnector.Source, _]
            or ["import", CadaConnector.Source, _, _]
            or ["rebuild", _]
            or ["collection-status"] or ["quality"] or ["retry-outbox", _]
            or ["identity", "revoke" or "restore"]
            or ["enrich", EntrepriseConnector.Source or CanonicalBodaccMandates.Source or HatvpMobilityOpinionObservations.Source
                or EmployerAffiliationConnector.Source or SenateAffiliationEnrichment.Source
                or AssembleeAffiliationEnrichment.Source or GroupeSosNewsConnector.Source]
            or ["withdraw", _, "document" or "observation"]))
        {
            Console.Error.WriteLine("Usage : Demotrack [api|worker|migrate|collection-status|quality|retry-outbox <event-id>|import <source> [archive JORF|période DECP|SIREN|année des amendements|nombre de preuves HATVP]|import assemblee-hearings <auto|publication:YYYY-MM-DD..YYYY-MM-DD|YYYY-MM-DD[/clé du rapport]>|import senat-hearings <auto|YYYY-MM-DD..YYYY-MM-DD|/rap/rapport/page.html>|import <france-invest-studies|groupe-sos-news> <auto|YYYY-MM-DD..YYYY-MM-DD>|import cada <manifeste> <pièce>|enrich <bodacc|entreprises|hatvp-mobility-opinions|employer-affiliation|senate-affiliation-search|assemblee-affiliation-search|groupe-sos-news>|rebuild <source>|withdraw <source> <scope>|identity revoke|identity restore].");
            return 2;
        }

        if (args is ["import", var retiredSource] && HistoricalManualSources.Contains(retiredSource))
        {
            Console.Error.WriteLine($"La source historique {retiredSource} conserve ses lots existants. Sa collecte est arrêtée.");
            return 2;
        }

        if (args is ["import", AssembleeHearingConnector.Source, ..] &&
            (args.Length != 3 || !CanonicalImports.IsSupported(AssembleeHearingConnector.Source, args[2])))
        {
            Console.Error.WriteLine("Fournir auto, une fenêtre publication:YYYY-MM-DD..YYYY-MM-DD de 31 jours maximum ou la date de dépôt au format YYYY-MM-DD, suivie éventuellement de /<clé du rapport>.");
            return 2;
        }

        if (args is ["import", SenatHearingObservations.Source, ..] &&
            (args.Length != 3 || !CanonicalImports.IsSupported(SenatHearingObservations.Source, args[2])))
        {
            Console.Error.WriteLine("Fournir auto, une fenêtre inclusive de 31 jours maximum au format YYYY-MM-DD..YYYY-MM-DD ou le chemin d’une annexe du Sénat.");
            return 2;
        }

        if (args is ["import", FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source, ..] &&
            (args.Length != 3 || !CanonicalImports.IsSupported(args[1], args[2])))
        {
            Console.Error.WriteLine("Fournir auto ou une fenêtre de publication inclusive de 31 jours maximum au format YYYY-MM-DD..YYYY-MM-DD.");
            return 2;
        }

        var retryEventId = Guid.Empty;
        if (args is ["retry-outbox", var eventId] && (!Guid.TryParse(eventId, out retryEventId) || retryEventId == Guid.Empty))
        {
            Console.Error.WriteLine("Fournir l’identifiant UUID de l’événement d’observation à remettre en attente de publication.");
            return 2;
        }

        var builder = WebApplication.CreateBuilder();
        Configure(builder, "demotrack-canonical", maxPoolSize: 32, prepareReads: args is [] or ["api"]);
        builder.Services.AddProblemDetails();
        builder.Services.AddOpenApi();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetConcurrencyLimiter("public-api",
                    _ => new ConcurrencyLimiterOptions { PermitLimit = 16, QueueLimit = 4 }));
        });
        RegisterEnrichment(builder.Services);
        RegisterImports(builder.Services);
        builder.Services.AddSingleton<CollectionScheduleStore>();
        builder.Services.AddSingleton<PostgreSqlOutbox>();
        builder.Services.AddSingleton<IdentityProjection>();
        builder.Services.AddSingleton<CanonicalMaintenance>();
        builder.Services.AddSingleton<CanonicalIdentityExclusions>();
        builder.Services.AddSingleton<CanonicalReads>();
        builder.Services.AddSingleton<CanonicalIdentityReads>();
        builder.Services.AddSingleton<CanonicalParliamentReads>();
        builder.Services.AddSingleton<CanonicalAmendmentReads>();
        builder.Services.AddSingleton<CanonicalProcurementReads>();
        builder.Services.AddSingleton<CanonicalBodaccReads>();
        builder.Services.AddSingleton<CanonicalGraphStore>();
        builder.Services.AddSingleton<CanonicalSearch>();
        builder.Services.AddSingleton<CanonicalLobbyingReads>();
        builder.Services.AddSingleton<CanonicalAssemblyCollaborations>();
        builder.Services.AddSingleton<CanonicalDeclaredCollaborations>();
        builder.Services.AddSingleton<CanonicalSharedEmployers>();
        builder.Services.AddSingleton<CanonicalPreventionReads>();
        builder.Services.AddSingleton<CanonicalPublicationReads>();
        builder.Services.AddSingleton<CanonicalDirectoryReads>();
        builder.Services.AddSingleton<CanonicalPublicEvidence>();

        await using var app = builder.Build();
        using var stopping = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs signal)
        {
            signal.Cancel = true;
            stopping.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            if (args is ["quality"])
            {
                var report = await app.Services.GetRequiredService<CanonicalMaintenance>().CheckIntegrityAsync(stopping.Token);
                Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
                return 0;
            }

            await app.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(stopping.Token);
            if (args is ["migrate"])
            {
                return 0;
            }

            if (args is ["collection-status"])
            {
                var store = app.Services.GetRequiredService<CollectionScheduleStore>();
                var schedules = await store.StatusAsync(stopping.Token);
                var backlog = await store.ProjectionBacklogAsync(stopping.Token);
                var maintenance = app.Services.GetRequiredService<CanonicalMaintenance>();
                var documentaryReview = await maintenance.DocumentaryReviewStatusAsync(stopping.Token);
                var registryFollowups = await maintenance.RegistryFollowupsStatusAsync(stopping.Token);
                var outbox = app.Services.GetRequiredService<PostgreSqlOutbox>();
                var failedObservations = await outbox.RecentFailedObservationsAsync(stopping.Token);
                var failedProjections = await outbox.RecentFailedProjectionsAsync(stopping.Token);
                var publishedWithoutReceipt = await outbox.PublishedWithoutReceiptAsync(stopping.Token);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schedules, backlog.PendingProjections, backlog.ActivePendingProjections,
                    failedObservations, failedProjections, documentaryReview, registryFollowups, publishedWithoutReceipt
                }, JsonSerializerOptions.Web));
                return 0;
            }

            if (args is ["retry-outbox", _])
            {
                var requeued = await app.Services.GetRequiredService<PostgreSqlOutbox>()
                    .RetryObservationAsync(retryEventId, stopping.Token);
                if (!requeued)
                {
                    Console.Error.WriteLine("Aucun événement d’observation de la version courante en échec définitif ou publié sans reçu de projection ne correspond à cet identifiant.");
                    return 1;
                }

                app.Logger.LogInformation("Événement {EventId} remis en attente de publication.", retryEventId);
                return 0;
            }

            if (args is ["import", CadaConnector.Source, var manifest, var piece])
            {
                try
                {
                    LogImport(CadaConnector.Source, await app.Services.GetRequiredService<CanonicalImports>()
                        .ImportCadaAsync(manifest, piece, stopping.Token));
                    return 0;
                }
                catch (InvalidDataException error)
                {
                    Console.Error.WriteLine(error.Message);
                    return 1;
                }
            }

            if (args is ["import", var source, ..])
            {
                var selector = args.Length == 3 ? args[2] : "";
                if (!CanonicalImports.IsSupported(source, selector))
                {
                    Console.Error.WriteLine("Source ou paramètre de collecte invalide.");
                    return 2;
                }

                SnapshotResult result;
                try
                {
                    result = await app.Services.GetRequiredService<CanonicalImports>().ImportAsync(source, selector, stopping.Token);
                }
                catch (ArgumentOutOfRangeException error) when (error.ParamName == nameof(selector))
                {
                    Console.Error.WriteLine("Le paramètre de collecte est hors limites.");
                    return 2;
                }
                catch (Exception error) when (source == InpiConnector.Source
                    && error is InvalidOperationException or InvalidDataException)
                {
                    Console.Error.WriteLine(error.Message);
                    return 1;
                }
                catch (Exception error) when ((source is AssembleeHearingConnector.Source or SenatHearingObservations.Source
                    or FranceInvestStudiesConnector.Source or GroupeSosNewsConnector.Source)
                    && !stopping.IsCancellationRequested
                    && error is InvalidDataException or HttpRequestException or OperationCanceledException
                        or IOException)
                {
                    Console.Error.WriteLine(error.Message);
                    return 1;
                }

                LogImport(source, result);
                if (source == JorfConnector.Source && selector == "auto" &&
                    result.Outcome is "partial" or "invalid-edition")
                    return 1;
                if (source is AssembleeHearingConnector.Source or SenatHearingObservations.Source or FranceInvestStudiesConnector.Source
                    or GroupeSosNewsConnector.Source
                    && result.Outcome is "partial" or "invalid-edition")
                    return 1;
                return source == EntrepriseConnector.Source && result.Revision == 0 &&
                    result.Outcome is not ("no-result" or "withdrawn" or "superseded") ? 1 : 0;
            }

            if (args is ["rebuild", var rebuildSource])
            {
                var rebuilt = await app.Services.GetRequiredService<CanonicalMaintenance>().RebuildAsync(rebuildSource, stopping.Token);
                return rebuilt ? 0 : 1;
            }

            if (args is ["identity", var action])
            {
                try
                {
                    var changed = await app.Services.GetRequiredService<CanonicalIdentityExclusions>()
                        .ApplyAsync(restore: action == "restore", Console.In, stopping.Token);
                    app.Logger.LogInformation("Associations d’identité mises à jour. {Count} exclusions modifiées.", changed);
                    return 0;
                }
                catch (InvalidDataException error)
                {
                    Console.Error.WriteLine(error.Message);
                    return 2;
                }
            }

            if (args is ["enrich", var kind])
            {
                var provider = app.Services.GetServices<IEnrichmentProvider>().Single(candidate => candidate.Kind == kind);
                var outcome = await app.Services.GetRequiredService<CanonicalEnrichment>()
                    .RunOneAsync(provider, EnrichmentExecution.CommandLine, stopping.Token);
                app.Logger.LogInformation("Enrichissement {Source} {Outcome}.", kind, outcome ?? "empty");
                return 0;
            }

            if (args is ["withdraw", var withdrawalSource, var scope])
            {
                var key = await Console.In.ReadLineAsync(stopping.Token);
                if (string.IsNullOrWhiteSpace(key))
                {
                    Console.Error.WriteLine("Fournir la clé de la source sur l’entrée standard.");
                    return 2;
                }

                await app.Services.GetRequiredService<CanonicalMaintenance>().WithdrawAsync(
                    withdrawalSource, scope, key, stopping.Token);
                return 0;
            }
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }

        app.UseExceptionHandler();
        app.UseRateLimiter();
        app.MapOpenApi();
        app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
        app.MapGet("/health", async (NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(token);
                await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", commandTimeout: 2, cancellationToken: token));
                return Results.Ok(new { status = "ready" });
            }
            catch (NpgsqlException) when (!token.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });
        if (builder.Configuration.GetValue("Canonical:PublishReads", true))
        {
            CanonicalReads.MapCanonicalReads(app);
            CanonicalIdentityReads.MapRoutes(app);
            CanonicalParliamentReads.MapRoutes(app);
            CanonicalAmendmentReads.MapRoutes(app);
            CanonicalProcurementReads.MapRoutes(app);
            CanonicalLegalUnits.MapCanonicalReads(app);
            CanonicalBodaccReads.MapRoutes(app);
            CanonicalGraphEndpoints.Map(app);
            CanonicalSearch.MapRoutes(app);
            CanonicalLobbyingReads.MapRoutes(app);
            CanonicalAssemblyCollaborations.MapRoutes(app);
            CanonicalDeclaredCollaborations.MapRoutes(app);
            CanonicalSharedEmployers.MapRoutes(app);
            CanonicalPreventionReads.MapRoutes(app);
            CanonicalPublicationReads.MapRoutes(app);
            CanonicalDirectoryReads.MapRoutes(app);
            CanonicalPublicEvidence.MapRoutes(app);
        }

        await app.RunAsync();
        return 0;

        void LogImport(string source, SnapshotResult result) =>
            app.Logger.LogInformation("Import {Source} {BatchId} révision {Revision} {Outcome}. {Count} observations.",
                source, result.BatchId, result.Revision, result.Outcome, result.Observations);
    }

    private static void RegisterImports(IServiceCollection services, bool scheduled = false)
    {
        if (scheduled)
            services.AddTransient<CollectionRateLimitHandler>();
        foreach (var source in new[] { JorfConnector.Source, HatvpParliamentReferences.ClientName,
            DecpConnector.Source, AmendmentsConnector.AssembleeSource, AmendmentsConnector.SenatSource,
            CanonicalHatvpMunicipalRegistry.Source, FranceInvestStudiesConnector.Source })
            RegisterProviderClient(services, source, scheduled);

        foreach (var snapshot in CanonicalSnapshotSources.All)
        {
            if (snapshot.OwnHttpClient)
                RegisterProviderClient(services, snapshot.Key, scheduled);
            if (snapshot.Connector is { } connector)
                services.AddSingleton(connector);
            services.AddSingleton(typeof(ISourceConnector), snapshot.Observations);
        }

        services.AddSingleton<SenatAgasConnector>();
        services.AddSingleton<CanonicalSenatAgas>();
        services.AddSingleton<JorfConnector>();
        services.AddSingleton<HatvpParliamentReferences>();
        services.AddSingleton<CanonicalHatvpParliamentIdentity>();
        services.AddSingleton<HatvpMunicipalRegistryConnector>();
        services.AddSingleton<CanonicalHatvpMunicipalRegistry>();
        services.AddSingleton<DecpConnector>();
        services.AddSingleton<DecpObservations>();
        services.AddSingleton<FranceInvestStudiesConnector>();
        services.AddSingleton<AssembleeVotes>();
        services.AddSingleton<SenatVotes>();
        services.AddSingleton<ParliamentVoteObservations>();
        services.AddSingleton<AmendmentsConnector>();
        services.AddSingleton<ParliamentAmendmentObservations>();
        services.AddSingleton<JorfObservations>();
        InpiConnector.AddClient(services);
        services.AddSingleton<InpiConnector>();
        services.AddSingleton<CanonicalRneObservations>();
        services.AddSingleton<JorfCatalogueReader>();
        services.AddSingleton<CanonicalImports>();
    }

    private static void RegisterEnrichment(IServiceCollection services)
    {
        RegisterProviderClient(services, EntrepriseConnector.Source);
        RegisterProviderClient(services, CanonicalBodaccMandates.Source);
        services.AddTransient<CollectionRateLimitHandler>();
        RegisterProviderClient(services, HatvpMobilityOpinionObservations.Source, scheduled: true);
        RegisterProviderClient(services, AssembleeHearingConnector.Source, scheduled: true);
        RegisterProviderClient(services, SenatHearingObservations.Source, scheduled: true);
        RegisterProviderClient(services, GroupeSosNewsConnector.Source, scheduled: true);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<EntrepriseConnector>();
        services.AddSingleton<CanonicalLegalUnits>();
        services.AddSingleton<CanonicalBodaccMandates>();
        services.AddSingleton<HatvpMobilityOpinionConnector>();
        services.AddSingleton<HatvpMobilityOpinionObservations>();
        services.AddSingleton<EmployerAffiliationConnector>();
        services.AddSingleton<AssembleeHearingConnector>();
        services.AddSingleton<SenatHearingObservations>();
        services.AddSingleton<GroupeSosNewsConnector>();
        services.AddSingleton<SnapshotStore>();
        services.AddSingleton<ParliamentaryAffiliationSearch>();
        services.AddSingleton<EnrichmentQueue>();
        services.AddSingleton<IEnrichmentProvider, LegalUnitEnrichment>();
        services.AddSingleton<IEnrichmentProvider, BodaccMandateEnrichment>();
        services.AddSingleton<IEnrichmentProvider, HatvpMobilityOpinionEnrichment>();
        services.AddSingleton<IEnrichmentProvider, EmployerAffiliationEnrichment>();
        services.AddSingleton<IEnrichmentProvider, SenateAffiliationEnrichment>();
        services.AddSingleton<IEnrichmentProvider, AssembleeAffiliationEnrichment>();
        services.AddSingleton<IEnrichmentProvider, GroupeSosAffiliationEnrichment>();
        services.AddSingleton<CanonicalEnrichment>();
    }

    private static void RegisterProviderClient(IServiceCollection services, string source, bool scheduled = false)
    {
        var client = services.AddHttpClient(source, http =>
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)"))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        if (scheduled)
            client.AddHttpMessageHandler<CollectionRateLimitHandler>();
    }

    private static void Configure(IHostApplicationBuilder builder, string service, int maxPoolSize, bool prepareReads = false)
    {
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(ConnectionString(builder.Configuration, maxPoolSize, prepareReads)));
        builder.Services.AddSingleton<PostgreSqlMigrator>();

        var console = builder.Configuration.GetValue<bool>("Telemetry:Console");
        var otlp = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
        builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService(service))
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation()
                    .AddSource(Telemetry.Name, DiagnosticHeaders.DefaultListenerName, "Npgsql")
                    .AddProcessor(new HttpUrlRedaction());
                if (console) tracing.AddConsoleExporter();
                if (otlp) tracing.AddOtlpExporter();
            })
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddMeter(Telemetry.Name, "Npgsql");
                if (console) metrics.AddConsoleExporter();
                if (otlp) metrics.AddOtlpExporter();
            });
        builder.Logging.AddOpenTelemetry(options =>
        {
            options.IncludeScopes = true;
            if (console) options.AddConsoleExporter();
            if (otlp) options.AddOtlpExporter();
        });
    }

    private static string ConnectionString(IConfiguration configuration, int maxPoolSize, bool prepareReads)
    {
        var connectionString = configuration.GetConnectionString("Demotrack");
        var settings = connectionString is not null ? new NpgsqlConnectionStringBuilder(connectionString) : new NpgsqlConnectionStringBuilder
        {
            Host = configuration["Postgres:Host"] ?? "localhost",
            Port = configuration.GetValue("Postgres:Port", 5432),
            Database = configuration["Postgres:Database"] ?? "demotrack",
            Username = configuration["Postgres:Username"] ?? "demotrack",
            Password = configuration["Postgres:Password"]
                ?? throw new InvalidOperationException("Configurer Postgres__Password ou ConnectionStrings__Demotrack.")
        };
        if (!settings.ShouldSerialize("Maximum Pool Size"))
            settings.MaxPoolSize = configuration.GetValue("Postgres:MaxPoolSize", maxPoolSize);
        if (prepareReads && !settings.ShouldSerialize("Max Auto Prepare"))
        {
            settings.MaxAutoPrepare = 32;
            if (!settings.ShouldSerialize("Auto Prepare Min Usages"))
                settings.AutoPrepareMinUsages = 2;
        }
        return settings.ConnectionString;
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
