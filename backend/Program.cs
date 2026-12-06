using System.Threading.RateLimiting;
using Demotrack;
using Demotrack.Graph;
using Demotrack.Ingestion;
using Neo4j.Driver;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder();
var consoleTelemetry = builder.Configuration.GetValue<bool>("Telemetry:Console");
var otlpTelemetry = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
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
builder.Services.AddSingleton<EntrepriseConnector>();
builder.Services.AddSingleton<EntrepriseImport>();
builder.Services.AddHostedService<DailyImports>();
foreach (var source in new[] { DilaConnector.Source, JorfConnector.Source, HatvpConnector.Source, EntrepriseConnector.Source })
{
    builder.Services.AddHttpClient(source, client =>
    {
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)");
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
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
        tracing.AddAspNetCoreInstrumentation(options =>
            options.EnrichWithHttpResponse = (activity, _) => activity.SetTag("url.query", null))
            .AddHttpClientInstrumentation().AddSource(Telemetry.Name);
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
var graph = app.Services.GetRequiredService<GraphStore>();

if (args.Length != 0)
{
    if (args is not (["import", "dila" or "hatvp"] or ["import", "jorf" or "entreprises", _] or ["withdraw", _, _]))
    {
        Console.Error.WriteLine("Usage : Demotrack import dila | import hatvp | import jorf <stock|archive> | import entreprises <SIREN> | withdraw <id> <motif>");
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
    await graph.InitializeAsync(command.Token);
    if (args[0] == "import")
    {
        var success = args[1] switch
        {
            "dila" => await app.Services.GetRequiredService<DilaImport>().RunAsync(command.Token),
            "hatvp" => await app.Services.GetRequiredService<HatvpImport>().RunAsync(command.Token),
            "entreprises" => await app.Services.GetRequiredService<EntrepriseImport>().RunAsync(args[2], command.Token),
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
app.MapGet("/health", async (CancellationToken cancellationToken) =>
{
    await graph.CheckAsync(cancellationToken);
    return Results.Ok(new { status = "ready" });
});
app.MapPublicApi();
await app.RunAsync();
return 0;
