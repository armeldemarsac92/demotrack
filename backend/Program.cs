using System.Threading.RateLimiting;
using Demotrack;
using Demotrack.Canonical;
using Demotrack.Events;
using Demotrack.Graph;
using Demotrack.Ingestion;
using Demotrack.Workers;
using MassTransit.Logging;
using Neo4j.Driver;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder();
if (args is ["canonical", "migrate"])
{
    var postgres = builder.Configuration.GetConnectionString("Demotrack")
        ?? throw new InvalidOperationException("Configurer ConnectionStrings__Demotrack.");
    await using var dataSource = NpgsqlDataSource.Create(postgres);
    await new PostgreSqlMigrator(dataSource).ApplyAsync(CancellationToken.None);
    return 0;
}

var consoleTelemetry = builder.Configuration.GetValue<bool>("Telemetry:Console");
var otlpTelemetry = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ =>
{
    var uri = builder.Configuration["Neo4j:Uri"] ?? "bolt://localhost:7687";
    var password = builder.Configuration["Neo4j:Password"];
    if (string.IsNullOrWhiteSpace(password))
    {
        throw new InvalidOperationException("Configurer Neo4j__Password.");
    }

    return GraphDatabase.Driver(uri, AuthTokens.Basic("neo4j", password),
        options => options.WithConnectionTimeout(TimeSpan.FromSeconds(10))
            .WithMaxTransactionRetryTime(TimeSpan.FromSeconds(10)));
});
builder.Services.AddSingleton<GraphStore>();
builder.Services.AddSingleton<ImportRunner>();
builder.Services.AddSingleton<DilaConnector>();
builder.Services.AddSingleton<DilaImport>();
builder.Services.AddSingleton<JorfConnector>();
builder.Services.AddSingleton<JorfImport>();
builder.Services.AddSingleton<HatvpConnector>();
builder.Services.AddSingleton<HatvpImport>();
builder.Services.AddSingleton<HatvpParliamentReferences>();
builder.Services.AddSingleton<HatvpParliamentProofWorker>();
builder.Services.AddSingleton<HatvpBodaccWorker>();
builder.Services.AddSingleton<HatvpMunicipalRegistryConnector>();
builder.Services.AddSingleton<HatvpMunicipalRegistryWorker>();
builder.Services.AddSingleton<EntrepriseConnector>();
builder.Services.AddSingleton<EntrepriseImport>();
builder.Services.AddSingleton<AssembleeConnector>();
builder.Services.AddSingleton<AssembleeImport>();
builder.Services.AddSingleton<AssembleeVotes>();
builder.Services.AddSingleton<SenatConnector>();
builder.Services.AddSingleton<SenatAgasConnector>();
builder.Services.AddSingleton<SenatAgasImport>();
builder.Services.AddSingleton<SenatImport>();
builder.Services.AddSingleton<SenatVotes>();
builder.Services.AddSingleton<ParliamentVotesImport>();
builder.Services.AddSingleton<AmendmentsConnector>();
builder.Services.AddSingleton<AmendmentsImport>();
builder.Services.AddSingleton<DecpConnector>();
builder.Services.AddSingleton<DecpImport>();
builder.Services.AddSingleton<LobbyingConnector>();
builder.Services.AddSingleton<LobbyingImport>();
builder.Services.AddSingleton<EthicsConnector>();
builder.Services.AddSingleton<RecusalConnector>();
builder.Services.AddSingleton<PreventionImport>();
builder.Services.AddSingleton<WikidataConnector>();
builder.Services.AddSingleton<WikidataImport>();
builder.Services.AddSingleton<CadaConnector>();
builder.Services.AddSingleton<InpiConnector>();
builder.Services.AddSingleton<InternalDocumentImport>();
InpiConnector.AddClient(builder.Services);
builder.Services.AddSingleton<BiographyConnector>();
builder.Services.AddSingleton<EcologieBiographyConnector>();
builder.Services.AddSingleton<BercyBiographyConnector>();
builder.Services.AddSingleton<BiographyImport>();
builder.Services.AddSingleton<JorfCatalogueReader>();
builder.Services.AddSingleton<DailyImportWorker>();
builder.Services.AddSingleton<IdentityReconciler>();
builder.Services.AddSingleton<QualityChecks>();
if (args is ["worker"])
{
    builder.Services.AddEventDelivery<SnapshotProjectionConsumer>(builder.Configuration);
    builder.Services.AddHostedService(provider => provider.GetRequiredService<DailyImportWorker>());
}
foreach (var source in new[]
{
    DilaConnector.Source, JorfConnector.Source, HatvpConnector.Source, HatvpParliamentReferences.ClientName,
    GraphStore.HatvpBodaccSource, HatvpMunicipalRegistryConnector.Source, EntrepriseConnector.Source,
    AssembleeConnector.Source, AssembleeConnector.ArchiveSource, SenatConnector.Source, BiographyConnector.Source, EcologieBiographyConnector.Source,
    BercyBiographyConnector.Source, DecpConnector.Source, LobbyingConnector.Source,
    EthicsConnector.Source, RecusalConnector.Source, WikidataConnector.Source,
    AmendmentsConnector.AssembleeSource, AmendmentsConnector.SenatSource, "source-check"
})
{
    var sourceClient = builder.Services.AddHttpClient(source, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    if (source is HatvpParliamentReferences.ClientName or GraphStore.HatvpBodaccSource or EcologieBiographyConnector.Source or EntrepriseConnector.Source)
        sourceClient.RemoveAllLoggers();
}
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
        RateLimitPartition.GetConcurrencyLimiter(
            "public-api", _ => new ConcurrencyLimiterOptions { PermitLimit = 16, QueueLimit = 4 }));
});
builder.Services.AddOpenTelemetry().ConfigureResource(resource => resource.AddService("demotrack"))
    .WithTracing(tracing =>
    {
        tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation()
            .AddSource(Telemetry.Name, DiagnosticHeaders.DefaultListenerName)
            .AddProcessor(new HttpUrlRedaction());
        if (consoleTelemetry) tracing.AddConsoleExporter();
        if (otlpTelemetry) tracing.AddOtlpExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddMeter(Telemetry.Name);
        if (consoleTelemetry) metrics.AddConsoleExporter();
        if (otlpTelemetry) metrics.AddOtlpExporter();
    });
builder.Logging.AddOpenTelemetry(options =>
{
    options.IncludeScopes = true;
    if (consoleTelemetry) options.AddConsoleExporter();
    if (otlpTelemetry) options.AddOtlpExporter();
});

await using var app = builder.Build();

if (args is ["verify" or "import", SenatAgasConnector.Source] or ["projection", "rebuild", SenatAgasConnector.Source]
    && !builder.Configuration.GetValue<bool>(SenatAgasConnector.EnabledKey))
{
    Console.Error.WriteLine("Configurer SenatAgas__Enabled=true sur une instance de qualification interne.");
    return 2;
}

if (args is ["verify", "senat-agas"])
{
    try
    {
        var snapshot = await app.Services.GetRequiredService<SenatAgasConnector>()
            .ReadAsync(app.Lifetime.ApplicationStopping);
        var corroborated = snapshot.Rows.Count(row => row.EmployerCandidate is not null);
        var collaborators = snapshot.Rows.ToLookup(row => row.CollaboratorDisplayName, StringComparer.Ordinal);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
        {
            snapshot.Edition, snapshot.AcquiredAt, snapshot.Pages, Rows = snapshot.Rows.Count,
            EmployerLabels = snapshot.Rows.Select(row => row.EmployerLabel).Distinct(StringComparer.Ordinal).Count(),
            CollaboratorLabels = collaborators.Count,
            LabelsSharedAcrossEmployers = collaborators.Count(group =>
                group.Select(row => row.EmployerLabel).Distinct(StringComparer.Ordinal).Skip(1).Any()),
            CorroboratedRows = corroborated, UnresolvedRows = snapshot.Rows.Count - corroborated,
            snapshot.PdfSha256, snapshot.AlphabeticalSha256, snapshot.DirectorySha256, snapshot.SenateExportSha256
        }));
        return 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Échec de la qualification AGAS ({exception.GetType().Name}).");
        return 1;
    }
}

var graph = app.Services.GetRequiredService<GraphStore>();

if (args is ["worker"])
{
    await graph.InitializeAsync(app.Lifetime.ApplicationStopping);
    await app.RunAsync();
    return 0;
}

if (args.Length != 0)
{
    if (args is not (["import", "dila" or "hatvp" or "assemblee" or AssembleeConnector.ArchiveSource or "senat"
        or SenatAgasConnector.Source or "assemblee-votes" or "senat-votes"
        or "biographies" or EcologieBiographyConnector.Source or BercyBiographyConnector.Source or "lobbying" or "ethics" or "recusals"
        or PreventionImport.ArchiveSource or "wikidata"
        or "assemblee-amendments" or "senat-amendments"]
        or ["import", "jorf" or "entreprises" or "biographies" or "decp" or "inpi", _]
        or ["import", "cada", _, _] or ["verify", "recusals-archives"] or ["withdraw", _, _]
        or ["purge-withdrawn", _] or ["identity", "audit" or "reconcile"]
        or ["identity", "revoke" or "restore", _] or ["sync"] or ["quality"]
        or ["quality", "coverage"]
        or ["outbox", "retry" or "replay", _] or ["outbox", "recover"]
        or ["projection", "rebuild", "entreprises", _]
        or ["projection", "rebuild", "wikidata" or "cada" or "identity"]
        or ["projection", "rebuild", "dila" or "hatvp" or "lobbying" or "ethics" or "recusals" or "biographies" or "jorf" or "decp"
            or EcologieBiographyConnector.Source or BercyBiographyConnector.Source or PreventionImport.ArchiveSource
            or "assemblee" or AssembleeConnector.ArchiveSource or "senat" or SenatAgasConnector.Source or "assemblee-votes" or "senat-votes"
            or "assemblee-amendments" or "senat-amendments"]))
    {
        Console.Error.WriteLine("Usage : Demotrack import <source> [paramètre] | withdraw <id> <motif>. Voir le README pour les sources et paramètres.");
        return 2;
    }

    using var command = new CancellationTokenSource();
    var traces = app.Services.GetRequiredService<TracerProvider>();
    var metrics = app.Services.GetRequiredService<MeterProvider>();
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        command.Cancel();
    };
    if (args is ["import", "inpi", _] && (string.IsNullOrWhiteSpace(builder.Configuration["Inpi:Username"]) ||
        string.IsNullOrWhiteSpace(builder.Configuration["Inpi:Password"])))
    {
        Console.Error.WriteLine(InpiConnector.AccessPrerequisite);
        return 2;
    }

    if (args is ["verify", "recusals-archives"])
    {
        var verified = await app.Services.GetRequiredService<RecusalConnector>().ReadHistoricalAsync(command.Token);
        foreach (var measure in verified)
        {
            Console.WriteLine($"Décret n° {measure.ActNumber} du {measure.SignedAt}. {measure.Locator}. {measure.ReferenceUrl}");
        }
        traces.ForceFlush();
        metrics.ForceFlush();
        return 0;
    }

    if (args is ["quality", "coverage"])
    {
        var report = await graph.ReadCareerCoverageAsync(DateTimeOffset.UtcNow.ToString("O"), command.Token);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
        traces.ForceFlush();
        return 0;
    }

    await graph.InitializeAsync(command.Token);
    if (args is ["quality"])
    {
        var report = await app.Services.GetRequiredService<QualityChecks>().RunAsync(command.Token);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
        traces.ForceFlush();
        metrics.ForceFlush();
        return 0;
    }

    if (args is ["outbox", "recover"])
    {
        var count = await graph.RecoverUnprojectedOutboxAsync(command.Token);
        Console.WriteLine($"{count} événements confirmés sans projection remis en file.");
        return 0;
    }

    if (args is ["projection", "rebuild", "entreprises", var rebuildSiren])
    {
        if (!EntrepriseConnector.IsSiren(rebuildSiren))
        {
            Console.Error.WriteLine("Indiquer un SIREN valide de neuf chiffres.");
            return 2;
        }
        var rebuilt = await graph.RebuildEntrepriseProjectionAsync(rebuildSiren, DateTimeOffset.UtcNow.ToString("O"), command.Token);
        Console.WriteLine(rebuilt ? "Projection juridique reconstruite." : "Aucune identité juridique validée à reconstruire.");
        traces.ForceFlush();
        return rebuilt ? 0 : 1;
    }

    if (args is ["projection", "rebuild", var projectionSource])
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var rebuilt = projectionSource switch
        {
            "identity" => await graph.RebuildCanonicalIdentitiesAsync(now, command.Token),
            WikidataConnector.Source or CadaConnector.Source =>
                await graph.RebuildInternalEvidenceAsync(projectionSource, now, command.Token),
            _ => await graph.RebuildSnapshotProjectionAsync(projectionSource, now, command.Token)
        };
        var label = projectionSource.ToUpperInvariant();
        Console.WriteLine(rebuilt ? $"Projection {label} reconstruite." : $"Aucune photographie {label} validée à reconstruire.");
        traces.ForceFlush();
        return rebuilt ? 0 : 1;
    }

    if (args is ["outbox", var operation, var eventId])
    {
        if (!Guid.TryParseExact(eventId, "D", out var parsedEventId))
        {
            Console.Error.WriteLine("Indiquer l’identifiant UUID de l’événement.");
            return 2;
        }
        var queued = await graph.RequeueOutboxAsync(parsedEventId, command.Token, includePublished: operation == "replay");
        Console.WriteLine(queued ? "Événement remis en file." : "Aucune livraison réactivable pour cet événement.");
        return queued ? 0 : 1;
    }

    if (args is ["sync"])
    {
        var success = await app.Services.GetRequiredService<DailyImportWorker>().RunOnceAsync(command.Token);
        traces.ForceFlush();
        metrics.ForceFlush();
        return success ? 0 : 1;
    }

    if (args is ["identity", "audit"])
    {
        var review = await graph.RecordIdentityCandidatesAsync(DateTimeOffset.UtcNow.ToString("O"), command.Token);
        Console.WriteLine($"{review.People} fiches réexaminées, {review.Names} clés de nom recalculées.");
        if (review.HasMore) Console.WriteLine("Des fiches restent à réexaminer.");
        traces.ForceFlush();
        return 0;
    }

    if (args is ["identity", "reconcile"])
    {
        var count = await app.Services.GetRequiredService<IdentityReconciler>().RunAsync(command.Token);
        Console.WriteLine($"{count} rapprochements validés et remis au worker de projection.");
        traces.ForceFlush();
        return 0;
    }

    if (args is ["identity", "revoke", var canonicalId])
    {
        var revoked = await graph.RevokeCanonicalIdentityAsync(canonicalId, DateTimeOffset.UtcNow.ToString("O"), command.Token);
        Console.WriteLine(revoked ? "Rapprochement révoqué." : "Aucun rapprochement actif à révoquer.");
        return revoked ? 0 : 1;
    }

    if (args is ["identity", "restore", var reviewedId])
    {
        var restored = await app.Services.GetRequiredService<IdentityReconciler>().RestoreAsync(reviewedId, command.Token);
        Console.WriteLine(restored ? "Rapprochement revalidé et remis en file." : "Aucun rapprochement révoqué avec des preuves actuelles concordantes.");
        return restored ? 0 : 1;
    }

    if (args is ["purge-withdrawn", var id])
    {
        var result = await graph.PurgeWithdrawnAsync(id, DateTimeOffset.UtcNow.ToString("O"), command.Token);
        Console.WriteLine($"{result.Status}. Nœuds supprimés {result.DeletedNodes}, liens de preuve supprimés {result.DeletedProofs}.");
        traces.ForceFlush();
        return result.Status is "purged" or "already_purged" ? 0 : 1;
    }

    if (args[0] == "import")
    {
        var success = args[1] switch
        {
            "dila" => await app.Services.GetRequiredService<DilaImport>().RunAsync(command.Token),
            "hatvp" => await app.Services.GetRequiredService<HatvpImport>().RunAsync(command.Token),
            "entreprises" => await app.Services.GetRequiredService<EntrepriseImport>().RunAsync(args[2], command.Token),
            "assemblee" => await app.Services.GetRequiredService<AssembleeImport>().RunAsync(command.Token),
            AssembleeConnector.ArchiveSource => await app.Services.GetRequiredService<AssembleeImport>().RunArchiveAsync(command.Token),
            "senat" => await app.Services.GetRequiredService<SenatImport>().RunAsync(command.Token),
            SenatAgasConnector.Source => await app.Services.GetRequiredService<SenatAgasImport>().RunAsync(command.Token),
            "assemblee-votes" => await app.Services.GetRequiredService<ParliamentVotesImport>().RunAsync(
                AssembleeVotes.Source, AssembleeConnector.Source,
                app.Services.GetRequiredService<AssembleeVotes>().ReadAsync(command.Token), command.Token),
            "senat-votes" => await app.Services.GetRequiredService<ParliamentVotesImport>().RunAsync(
                SenatVotes.Source, SenatConnector.Source,
                app.Services.GetRequiredService<SenatVotes>().ReadAsync(command.Token), command.Token),
            "assemblee-amendments" or "senat-amendments" =>
                await app.Services.GetRequiredService<AmendmentsImport>().RunAsync(args[1], command.Token),
            "biographies" => await app.Services.GetRequiredService<BiographyImport>().RunAsync(
                args.Length == 3 ? args[2] : Path.Combine(AppContext.BaseDirectory, BiographyConnector.DefaultManifestPath),
                command.Token),
            EcologieBiographyConnector.Source =>
                await app.Services.GetRequiredService<BiographyImport>().RunEcologieAsync(command.Token),
            BercyBiographyConnector.Source =>
                await app.Services.GetRequiredService<BiographyImport>().RunBercyAsync(command.Token),
            "decp" => await app.Services.GetRequiredService<DecpImport>().RunAsync(args[2], command.Token),
            "lobbying" => await app.Services.GetRequiredService<LobbyingImport>().RunAsync(command.Token),
            "ethics" or "recusals" or PreventionImport.ArchiveSource =>
                await app.Services.GetRequiredService<PreventionImport>().RunAsync(args[1], command.Token),
            "wikidata" => await app.Services.GetRequiredService<WikidataImport>().RunAsync(command.Token),
            "cada" => await app.Services.GetRequiredService<InternalDocumentImport>().ReadCadaAsync(args[2], args[3], command.Token),
            "inpi" => await app.Services.GetRequiredService<InternalDocumentImport>().ReadInpiAsync(args[2], command.Token),
            _ => await app.Services.GetRequiredService<JorfImport>().RunAsync(args[2], command.Token)
        };
        traces.ForceFlush();
        metrics.ForceFlush();
        return success ? 0 : 1;
    }

    if (string.IsNullOrWhiteSpace(args[2]) || args[2].Length > 120)
    {
        Console.Error.WriteLine("Le motif est obligatoire et limité à 120 caractères. Utiliser un motif sans donnée personnelle.");
        return 2;
    }

    await graph.WithdrawAsync(args[1], args[2], DateTimeOffset.UtcNow.ToString("O"), command.Token);
    traces.ForceFlush();
    return 0;
}

await graph.InitializeAsync(app.Lifetime.ApplicationStopping);
app.UseExceptionHandler();
app.UseRateLimiter();
app.MapOpenApi();
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
app.MapGet("/health", async (CancellationToken cancellationToken) =>
{
    try
    {
        await graph.CheckAsync(cancellationToken);
        return Results.Ok(new { status = "ready" });
    }
    catch (Neo4jException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Json(new { status = "not_ready" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapPublicApi();
await app.RunAsync();
return 0;
