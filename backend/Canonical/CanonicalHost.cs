using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using MassTransit.Logging;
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
            return await CanonicalWorker.RunAsync();

        var runApi = args is [] or ["api"];
        var retryEventId = Guid.Empty;
        if (!runApi && !CanonicalCommands.TryValidate(args, out retryEventId))
            return 2;

        var builder = WebApplication.CreateBuilder();
        Configure(builder, "demotrack-canonical", maxPoolSize: 32, prepareReads: runApi);
        CanonicalApi.RegisterServices(builder.Services, builder.Configuration);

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

            if (!runApi)
                return await CanonicalCommands.RunAsync(args, retryEventId, app.Services, app.Logger, stopping.Token);

            await app.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(stopping.Token);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }

        return await CanonicalApi.RunAsync(app);
    }

    internal static void RegisterImports(IServiceCollection services, bool scheduled = false)
    {
        if (scheduled)
            services.AddTransient<CollectionRateLimitHandler>();
        foreach (var source in new[] { JorfConnector.Source, HatvpParliamentReferences.ClientName,
            DecpConnector.Source, AmendmentsConnector.AssembleeSource, AmendmentsConnector.SenatSource,
            CanonicalHatvpMunicipalRegistry.Source, FranceInvestStudiesConnector.Source, EcologieBiographyConnector.Source,
            BercyBiographyConnector.Source })
            RegisterProviderClient(services, source, scheduled);

        foreach (var snapshot in CanonicalSnapshotSources.All)
        {
            if (snapshot.OwnHttpClient && snapshot.Key != HatvpConnector.Source)
                RegisterProviderClient(services, snapshot.Key, scheduled);
            if (snapshot.Connector is { } connector && snapshot.Key != HatvpConnector.Source)
                services.AddSingleton(connector);
            services.AddSingleton(typeof(ISourceConnector), snapshot.Observations);
        }

        services.AddSingleton<SenatAgasConnector>();
        services.AddSingleton<CanonicalSenatAgas>();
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
        InpiConnector.AddClient(services);
        services.AddSingleton<InpiConnector>();
        services.AddSingleton<CanonicalRneObservations>();
        services.AddSingleton<CanonicalImports>();
    }

    internal static void RegisterEnrichment(IServiceCollection services)
    {
        RegisterProviderClient(services, EntrepriseConnector.Source);
        RegisterProviderClient(services, CanonicalBodaccMandates.Source);
        services.AddTransient<CollectionRateLimitHandler>();
        RegisterProviderClient(services, HatvpConnector.Source, scheduled: true);
        RegisterProviderClient(services, HatvpMobilityOpinionObservations.Source, scheduled: true);
        RegisterProviderClient(services, AssembleeHearingConnector.Source, scheduled: true);
        RegisterProviderClient(services, SenatHearingObservations.Source, scheduled: true);
        RegisterProviderClient(services, GroupeSosNewsConnector.Source, scheduled: true);
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddSingleton<EntrepriseConnector>();
        services.AddSingleton<CanonicalLegalUnits>();
        services.AddSingleton<HatvpConnector>();
        services.AddSingleton<HatvpDeclarationAnalysis>();
        services.AddSingleton<HatvpMobilityOpinionConnector>();
        services.AddSingleton<MobilityReadingPilot>();
        services.AddSingleton<MobilityReadingPilotRun>();
        services.AddSingleton<MobilityResponsesClient>();
        services.AddSingleton<DocumentAnalysisStore>();
        services.AddSingleton<DocumentResponsesRun>();
        services.AddSingleton<OpenAiBatchClient>();
        services.AddSingleton<JorfConnector>();
        services.AddSingleton<JorfCatalogueReader>();
        services.AddSingleton<JorfArchiveMeasures>();
        services.AddSingleton<ConceptDecisionsClient>();
        services.AddSingleton<ConceptDecisionStore>();
        services.AddSingleton<ConceptDecisionEnrichment>();
        foreach (var name in new[] { MobilityResponsesClient.ClientName, ConceptDecisionsClient.ClientName })
            services.AddHttpClient(name, http => http.Timeout = TimeSpan.FromSeconds(75))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<EmployerAffiliationConnector>();
        services.AddSingleton<AssembleeHearingConnector>();
        services.AddSingleton<AssembleeHearingAnalysisEnrichment>();
        services.AddSingleton<SenatHearingObservations>();
        services.AddSingleton<SenateHearingAnalysisEnrichment>();
        services.AddSingleton<EcologieBiographyConnector>();
        services.AddSingleton<EcologieBiographyAnalysisEnrichment>();
        services.AddSingleton<BercyBiographyConnector>();
        services.AddSingleton<BercyBiographyAnalysisEnrichment>();
        services.AddSingleton<GroupeSosNewsConnector>();
        services.AddSingleton<SnapshotStore>();
        services.AddSingleton<ParliamentaryAffiliationSearch>();
        services.AddSingleton<EnrichmentQueue>();
        services.AddSingleton<IEnrichmentProvider, LegalUnitEnrichment>();
        services.AddSingleton<IEnrichmentProvider, CanonicalBodaccMandates>();
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<HatvpDeclarationAnalysis>());
        services.AddSingleton<IEnrichmentProvider, HatvpMobilityOpinionEnrichment>();
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<ConceptDecisionEnrichment>());
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<JorfArchiveMeasures>());
        services.AddSingleton<IEnrichmentProvider, EmployerAffiliationEnrichment>();
        services.AddSingleton<IEnrichmentProvider, SenateAffiliationEnrichment>();
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<SenateHearingAnalysisEnrichment>());
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<EcologieBiographyAnalysisEnrichment>());
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<BercyBiographyAnalysisEnrichment>());
        services.AddSingleton<IEnrichmentProvider>(provider => provider.GetRequiredService<AssembleeHearingAnalysisEnrichment>());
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

    internal static void Configure(IHostApplicationBuilder builder, string service, int maxPoolSize, bool prepareReads = false)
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
}
