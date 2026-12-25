using System.Threading.RateLimiting;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Knowledge;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalHost
{
    internal const string SenatAgasActivationRequired = "Configurer SenatAgas__Enabled=true sur une instance de qualification interne.";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["worker"])
            return await CanonicalWorker.RunAsync();

        var runApi = args is [] or ["api"];
        var enrichment = args is ["enrich", var kind] ? EnrichmentCatalog.Find(kind) : null;
        var queueConcept = args is ["queue-concept-decision"];
        var verifyAgas = args is ["verify", SenatAgasConnector.Source];
        var verifyRecusals = args is ["verify", "recusals-archives"];
        var importProofs = args is ["import", HatvpParliamentChecks.Source] or ["import", HatvpParliamentChecks.Source, _];
        var collectLegalUnit = args is ["import", EntrepriseConnector.Source or InpiConnector.Source, _] or ["enrich", EntrepriseConnector.Source];
        if (args is ["import" or "rebuild", EntrepriseConnector.Source or InpiConnector.Source, var siren] && !EntrepriseConnector.IsSiren(siren))
        {
            Console.Error.WriteLine("Indiquer un SIREN valide de neuf chiffres.");
            return 2;
        }
        var proofLimit = HatvpParliamentChecks.DefaultBatchSize;
        if (args is ["import", HatvpParliamentChecks.Source, var size] &&
            (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out proofLimit) ||
                proofLimit is < 1 or > HatvpParliamentChecks.BatchLimit))
        {
            Console.Error.WriteLine($"Indiquer un nombre de vérifications compris entre 1 et {HatvpParliamentChecks.BatchLimit}.");
            return 2;
        }
        var importContracts = args is ["import", DecpConnector.Source] or ["import", DecpConnector.Source, _];
        var jorf = args is ["import", JorfConnector.Source] or ["import", JorfConnector.Source, _];
        var directoryArchive = args is ["import", DilaConnector.Source, _];
        if (directoryArchive && !DateOnly.TryParseExact(args[2], "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _))
        {
            Console.Error.WriteLine("Indiquer la date d’édition de l’annuaire au format AAAA-MM-JJ.");
            return 2;
        }

        var archiveAdapter = args is ["import", var archiveSource, _] ? SourceCatalog.Find(archiveSource) : null;
        var sourceArchive = archiveAdapter?.AcceptsArchive == true;
        var archive = (jorf || directoryArchive || sourceArchive) && args.Length == 3 ? args[2] : null;
        if (sourceArchive && archiveAdapter!.ValidArchive is { } valid && !valid(archive!))
        {
            Console.Error.WriteLine("Le sélecteur d’édition demandé est invalide.");
            return 2;
        }

        if (jorf && archive is not null and not "auto" && !JorfConnector.IsArchiveSelector(archive))
        {
            Console.Error.WriteLine("Indiquer auto, stock, stock:AAAA, stock:AAAA-AAAA, stock:articles:JORFARTI… ou JORF_aaaaMMdd-HHmmss.tar.gz.");
            return 2;
        }
        var contractPeriod = importContracts && args.Length == 3 ? args[2] : null;
        if (contractPeriod is not null && !DecpConnector.IsPeriod(contractPeriod))
        {
            Console.Error.WriteLine("Indiquer une période DECP au format AAAA ou AAAA-MM.");
            return 2;
        }
        var importPiece = args is ["import", var pieceSource, var manifest, var document] &&
            SourceCatalog.Find(pieceSource) is { RequiresPiece: true } &&
            !string.IsNullOrWhiteSpace(manifest) && !string.IsNullOrWhiteSpace(document);
        var importSource = importPiece || verifyAgas || importProofs || importContracts || jorf || directoryArchive || sourceArchive ||
            args is ["import", var simple] && SourceCatalog.Find(simple) is { Import: not null, RequiresPiece: false } ||
            args is ["import", HatvpMunicipalChecks.Source] or ["import", JorfAttributions.Source, "stock"]
                or ["import", AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource, _]
            ? args[1] : null;
        int? amendmentYear = null;
        if (args is ["import", AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource, var selector])
        {
            var source = args[1];
            if (!ParliamentAmendments.TryYear(source, selector, TimeProvider.System.GetUtcNow().Year, out var year))
            {
                Console.Error.WriteLine($"Indiquer une année à quatre chiffres comprise entre {ParliamentAmendments.MinimumYear(source)} et l’année courante.");
                return 2;
            }
            amendmentYear = year;
        }
        if (!runApi && importSource is null && !verifyRecusals && !collectLegalUnit && enrichment is null && (args is not (["migrate"]
            or ["qualify-mobility"] or ["qualify-document"] or ["queue-concept-decision"] or ["rebuild", _] or ["rebuild", EntrepriseConnector.Source, _]
            or ["identity", "audit" or "reconcile" or "revoke" or "restore"] or ["identity", "revoke" or "restore", _]
            or ["retry-registry-followup", "directory" or "careers"] or ["withdraw", _, "document" or "observation"])
            || args.Any(string.IsNullOrWhiteSpace)))
        {

            Console.Error.WriteLine("Demotrack canonical [api|worker|migrate|import dila [AAAA-MM-JJ]|import <hatvp|ethics|hatvp-municipal-registry|lobbying|assemblee|assemblee-archives|senat|senat-agas|assemblee-votes|senat-votes>|import <assemblee-amendments|senat-amendments> [AAAA]|import jorf [auto|stock|stock:AAAA[-AAAA]|stock:articles:JORFARTI…|JORF_aaaaMMdd-HHmmss.tar.gz]|import jorf-attributions [stock]|import decp [AAAA|AAAA-MM]|import hatvp-parliament-proofs [1..96]|import <entreprises|inpi> <SIREN>|import recusals|import recusals-stock|import cada <manifeste> <pièce>|import wikidata|import biographies [manifeste]|import <ecologie-biographies|bercy-biographies>|import <assemblee-hearings|senat-hearings|groupe-sos-news|france-invest-studies> [sélecteur]|verify recusals-archives|verify senat-agas|enrich <hatvp|bodacc|entreprises|hatvp-mobility-opinions|ecologie-biographies|bercy-biographies|assemblee-hearings|senat-hearings|assemblee-affiliation-search|senate-affiliation-search|employer-affiliation|groupe-sos-news|france-invest-studies|concept-decisions>|queue-concept-decision|qualify-document|qualify-mobility|rebuild <source>|rebuild entreprises <SIREN>|identity <audit|reconcile|revoke [identifiant]|restore [identifiant]>|retry-registry-followup <directory|careers>|withdraw <source> <document|observation>]");

            return 2;
        }

        var builder = WebApplication.CreateBuilder();
        if (importSource is not null && SourceCatalog.Find(importSource)?.ManualActivation is { } requirement &&
            !builder.Configuration.GetValue<bool>(requirement.Key))
        {
            Console.Error.WriteLine(requirement.Message);
            return 2;
        }
        Configure(builder, "demotrack-canonical", 32, prepareReads: runApi);
        if (importSource is not null)
            RegisterImports(builder.Services, [importSource]);
        if (verifyRecusals)
            RegisterImports(builder.Services, [RecusalArchiveObservations.Source]);
        if (enrichment is not null)
        {
            if (enrichment.Source is { } source)
                RegisterImports(builder.Services, [source]);
            enrichment.Register?.Invoke(builder.Services);
        }
        if (args is ["qualify-document"])
        {
            builder.Services.TryAddSingleton(TimeProvider.System);
            SourceCatalog.RegisterDocumentBatches(builder.Services, builder.Configuration);
        }
        if (queueConcept)
            ConceptDecisionEnrichment.Register(builder.Services);
        if (collectLegalUnit)
            RegisterLegalUnits(builder.Services);
        if (args is ["import", InpiConnector.Source, _])
        {
            InpiConnector.AddClient(builder.Services).RemoveAllLoggers();
            builder.Services.AddSingleton<InpiConnector>();
            builder.Services.AddSingleton<RneImport>();
        }

        var publishReads = runApi && builder.Configuration.GetValue("Canonical:PublishReads", true);
        var redis = publishReads ? builder.Configuration.GetConnectionString("Redis") : null;
        if (runApi)
        {
            builder.Services.AddOpenApi();
            builder.Services.AddProblemDetails();
            builder.Services.AddRateLimiter(options =>
            {
                options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                    RateLimitPartition.GetConcurrencyLimiter(
                        "public-api", _ => new ConcurrencyLimiterOptions { PermitLimit = 16, QueueLimit = 4 }));
            });
            builder.Services.AddSingleton<CanonicalReads>();
            if (!string.IsNullOrWhiteSpace(redis))
                CanonicalOutputCache.Register(builder.Services, redis);
        }

        await using var app = builder.Build();
        if (verifyAgas)
            return await VerifySenatAgasAsync(app, requireUniqueMandate: true);
        if (verifyRecusals)
            return await VerifyRecusalsAsync(app);
        var token = app.Lifetime.ApplicationStopping;
        if (args is ["qualify-mobility" or "qualify-document"])
            return await QualifyAsync(app.Services,
                args[0] == "qualify-document", token);

        if (queueConcept || enrichment?.Kind == ConceptDecisionStore.Kind)
        {
            var concepts = app.Services.GetRequiredService<ConceptDecisionEnrichment>();
            if (!concepts.CanQualify)
            {
                Console.Error.WriteLine("Une qualification privée des concepts est requise.");
                return 2;
            }
            if (queueConcept)
            {
                try
                {
                    var pair = await ConceptDecisionEnrichment.ReadPairAsync(Console.OpenStandardInput(), token);
                    await app.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(token);
                    Console.WriteLine(await concepts.QueueAsync(pair, token));
                    return 0;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"Enregistrement du jugement de concept interrompu ({error.GetType().Name}).");
                    return 1;
                }
            }
            await app.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(token);
            return await EnrichmentCatalog.ExecuteAsync(enrichment!, app.Services, token);
        }
        await InitializeDatabaseAsync(app.Services, token);
        if (collectLegalUnit)
            return await RunLegalUnitCollectionAsync(args, app.Services, token);
        if (enrichment is not null)
            return await EnrichmentCatalog.ExecuteAsync(enrichment, app.Services, token);
        if (importSource is HatvpParliamentChecks.Source or HatvpMunicipalChecks.Source)
            return await RunHatvpProofImportAsync(app.Services, importSource, proofLimit, token);
        if (importSource is not null)
            return await RunImportAsync(app.Services, importSource, amendmentYear, contractPeriod, archive,
                importPiece ? args[2] : null, importPiece ? args[3] : null, token);
        if (!runApi)
            return await RunCommandAsync(args, app.Services, token);

        app.UseExceptionHandler();
        app.UseRateLimiter();
        if (!string.IsNullOrWhiteSpace(redis))
            CanonicalOutputCache.Use(app);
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
        if (publishReads)
            CanonicalReads.MapCanonicalReads(app);
        await app.RunAsync();
        return 0;
    }

    internal static async Task InitializeDatabaseAsync(IServiceProvider services, CancellationToken token)
    {
        await services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(token);
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await OfficialAppointmentRecovery.ApplyAsync(dataSource, token);
        await RecusalProjection.RecoverAsync(dataSource, token);
        await GovernmentIdentityProjection.RecoverAsync(dataSource, token);
        await MandateSummaryProjection.RecoverAsync(dataSource, token);
        await OfficialAffiliationProjection.RecoverAsync(dataSource, token);
    }

    internal static async Task<int> VerifySenatAgasAsync(WebApplication app, bool requireUniqueMandate)
    {
        try
        {
            var snapshot = await app.Services.GetRequiredService<SenatAgasConnector>()
                .ReadAsync(app.Lifetime.ApplicationStopping);
            var corroborated = snapshot.Rows.Count(row => row.EmployerCandidate is { } candidate &&
                (!requireUniqueMandate || candidate.MandateLocators.Count == 1));
            var collaborators = snapshot.Rows.ToLookup(row => row.CollaboratorDisplayName, StringComparer.Ordinal);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                snapshot.Edition,
                snapshot.AcquiredAt,
                snapshot.Pages,
                Rows = snapshot.Rows.Count,
                EmployerLabels = snapshot.Rows.Select(row => row.EmployerLabel).Distinct(StringComparer.Ordinal).Count(),
                CollaboratorLabels = collaborators.Count,
                LabelsSharedAcrossEmployers = collaborators.Count(group =>
                    group.Select(row => row.EmployerLabel).Distinct(StringComparer.Ordinal).Skip(1).Any()),
                CorroboratedRows = corroborated,
                UnresolvedRows = snapshot.Rows.Count - corroborated,
                snapshot.PdfSha256,
                snapshot.AlphabeticalSha256,
                snapshot.DirectorySha256,
                snapshot.SenateExportSha256
            }));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Échec de la qualification AGAS ({exception.GetType().Name}).");
            return 1;
        }
    }

    private static async Task<int> VerifyRecusalsAsync(WebApplication app)
    {
        try
        {
            var verified = await app.Services.GetRequiredService<RecusalConnector>().ReadHistoricalAsync(app.Lifetime.ApplicationStopping);
            foreach (var measure in verified.Measures)
                Console.WriteLine($"Décret n° {measure.ActNumber} du {measure.SignedAt}. {measure.Locator}. {measure.ReferenceUrl}");
            Console.WriteLine($"{verified.Measures.Count}/{verified.RegisteredEligible} articles vérifiés, {verified.Missing} absents, " +
                $"{verified.Ambiguous} ambigus, {verified.Unsupported} sans preuve exploitable.");
            return verified.Measures.Count > 0 ? 0 : 1;
        }
        catch (Exception error) when (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Vérification des déports interrompue ({error.GetType().Name}).");
            return 1;
        }
    }

    private static async Task<int> RunHatvpProofImportAsync(IServiceProvider services, string source, int limit, CancellationToken token)
    {
        try
        {
            var municipal = source == HatvpMunicipalChecks.Source;
            var count = municipal
                ? await services.GetRequiredService<HatvpMunicipalChecks>().CollectAsync(token)
                : await services.GetRequiredService<HatvpParliamentChecks>().CollectAsync(limit, token);
            Console.WriteLine(municipal ? $"Demotrack canonical {source} checked, mandats vérifiés {count}"
                : $"Demotrack canonical {source} checked, {count} XML vérifiés");
            return 0;
        }
        catch (HatvpRateLimitedException error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Collecte HATVP différée de {Math.Ceiling(error.RetryAfter.TotalSeconds)} secondes.");
            return 1;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Demotrack canonical {source} interrompu ({error.GetType().Name})");
            return 1;
        }
    }

    private static async Task<int> RunLegalUnitCollectionAsync(string[] args, IServiceProvider services,
        CancellationToken token)
    {
        try
        {
            var outcome = args switch
            {
                ["import", InpiConnector.Source, var siren] => (await services.GetRequiredService<RneImport>().ImportAsync(siren, token)).Outcome,
                ["import", EntrepriseConnector.Source, var siren] => await services.GetRequiredService<LegalUnitEnrichment>().ImportAsync(siren, token),
                _ => await services.GetRequiredService<LegalUnitEnrichment>().ProcessNextAsync(token)
            };
            Console.WriteLine($"Demotrack canonical {args[1]} {outcome ?? "empty"}");
            return outcome is null or EntrepriseObservation.Found or EntrepriseObservation.Restricted or EntrepriseObservation.OutsideScope
                or EntrepriseObservation.NoResult or "withdrawn" or "superseded"
                or "no-match" or "awaiting-evidence" or "ambiguous" or "accepted" or "unchanged" ? 0 : 1;
        }
        catch (InvalidOperationException error) when (error.Message == InpiConnector.AccessPrerequisite)
        {
            Console.Error.WriteLine(InpiConnector.AccessPrerequisite);
            return 1;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Demotrack canonical {args[1]} interrompu ({error.GetType().Name}).");
            return 1;
        }
    }

    private static async Task<int> RunImportAsync(IServiceProvider services, string source, int? amendmentYear,
        string? contractPeriod, string? archive, string? manifestPath, string? documentPath, CancellationToken token)
    {
        try
        {
            var result = await ImportAsync(services, source, token, amendmentYear: amendmentYear, contractPeriod: contractPeriod,
                archive: archive, manifestPath: manifestPath, documentPath: documentPath);
            if (result is null)
                return 1;

            Console.WriteLine($"Demotrack canonical {source} {result.Outcome}, revision {result.Revision}");
            return result.Outcome is "accepted" or "unchanged" or "preserved-current-edition" or "catch-up" or "analysis-queued" or "transfer-pending" ||
                SourceCatalog.Find(source)?.ImportSucceeded?.Invoke(result.Outcome) == true ? 0 : 1;
        }
        catch (PublicationRateLimitedException error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Demotrack canonical {source} différé jusqu’au {error.BlockedUntil:O} (HTTP {(int?)error.StatusCode}).");
            return 1;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Demotrack canonical {source} interrompu ({error.GetType().Name})");
            return 1;
        }
    }

    internal static async Task<SnapshotResult?> ImportAsync(IServiceProvider services, string source, CancellationToken token,
        DateTimeOffset? modifiedSince = null, int? amendmentYear = null, string? contractPeriod = null, string? archive = null,
        string? manifestPath = null, string? documentPath = null)
    {
        await services.GetRequiredService<JournalRecovery>().RecoverAsync(source, token, importing: true);
        var import = SourceCatalog.Get(source).Import ?? throw new ArgumentOutOfRangeException(nameof(source));
        return await import(services, new ImportSelection(archive, modifiedSince, amendmentYear, contractPeriod, manifestPath, documentPath), token);
    }

    internal static void RegisterImports(IServiceCollection services, IEnumerable<string> sources)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SnapshotStore>();
        var clients = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var adapter = SourceCatalog.Get(source);
            var client = adapter.Client ?? adapter.Source;
            if (clients.Add(client))
                RegisterSourceClient(services, client);
            adapter.Register(services);
        }
    }

    internal static void RegisterSourceClient(IServiceCollection services, string source) =>
        services.AddHttpClient(source, client =>
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Demotrack/0.1 (+https://github.com/armeldemarsac92/demotrack)"))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler(services => new PublicationCooldown(
                services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<TimeProvider>()))
            .RemoveAllLoggers();

    internal static void RegisterLegalUnits(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        RegisterSourceClient(services, EntrepriseConnector.Source);
        services.TryAddSingleton<EntrepriseConnector>();
        services.TryAddSingleton<LegalUnitEnrichment>();
    }

    private static async Task<int> QualifyAsync(IServiceProvider services, bool raw, CancellationToken token)
    {
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        var database = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database;
        if (database is null || !database.StartsWith("demotrack_qualification_", StringComparison.Ordinal))
            return 2;

        var options = new JsonSerializerOptions
        {
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            AllowDuplicateProperties = false
        };
        try
        {
            if (raw)
            {
                var job = await JsonSerializer.DeserializeAsync<ReadingPilot>(Console.OpenStandardInput(), options, token);
                if (job?.Database != database)
                    return 2;
                if (job.Publication is not null)
                {
                    if (job.RawAttemptId is not null)
                        return 2;
                    var admission = await new DocumentAdmission(dataSource).AcceptAsync(job.Approval, job.Publication, token);
                    if (admission is null)
                        return 1;
                    Console.WriteLine($"Demotrack canonical {admission.Outcome}, revision {admission.Revision}");
                    return 0;
                }
                var outcome = await DocumentQualification.ReadAsync(services, job.Approval, job.RawAttemptId, token);
                Console.WriteLine($"Demotrack canonical {outcome}");
                return outcome is "documented" or "normalized" || DocumentExtraction.AwaitingBatch(outcome) ? 0 : 1;
            }

            var pilot = await JsonSerializer.DeserializeAsync<MobilityPilot>(Console.OpenStandardInput(), options, token);
            if (pilot?.Database != database || string.IsNullOrWhiteSpace(pilot.RequestKey))
                return 2;

            var result = await new HatvpMobilityOpinionEnrichment(dataSource).QualifyAsync(pilot.RequestKey, pilot.Approval, token);
            if (result is null)
                return 1;
            Console.WriteLine($"Demotrack canonical {result.Outcome}, revision {result.Revision}");
            return 0;
        }
        catch (JsonException)
        {
            return 2;
        }
    }

    private sealed record ReadingPilot(string Database, DocumentApproval Approval, Guid? RawAttemptId = null,
        DocumentPublication? Publication = null);

    private sealed record MobilityPilot(string Database, string RequestKey, MobilityApproval Approval)
    {
        public override string ToString() => nameof(MobilityPilot);
    }

    internal static async Task<int> RunCommandAsync(string[] args, IServiceProvider services, CancellationToken token)
    {
        if (args is ["identity", ..])
            return await IdentityCommands.ExecuteAsync(args, services, token);

        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        if (args is ["retry-registry-followup", var kind])
        {
            if (await RegistryFollowup.RetryAsync(dataSource, kind, token))
            {
                Console.WriteLine($"Suivi du registre {kind} remis en attente.");
                return 0;
            }

            Console.Error.WriteLine("Aucun suivi en échec pour la révision active du registre.");
            return 1;
        }

        if (args is ["rebuild", EntrepriseConnector.Source, var siren])
        {
            var rebuilt = await new IdentityProjection(dataSource).RebuildLegalUnitAsync(siren, token);
            Console.WriteLine(rebuilt ? "Projection juridique reconstruite." : "Aucune édition du registre à reconstruire.");
            return rebuilt ? 0 : 1;
        }

        if (args is ["rebuild", var source])
        {
            try
            {
                var queued = await services.GetRequiredService<JournalRecovery>().RecoverAsync(source, token);
                var rebuilt = await new IdentityProjection(dataSource).RebuildAsync(source, token);
                return rebuilt || queued > 0 ? 0 : 1;
            }
            catch (NpgsqlException error) when (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Reconstruction interrompue ({error.SqlState ?? error.GetType().Name}).");
                return 1;
            }
        }

        if (args is ["withdraw", var withdrawalSource, var scope])
        {
            var key = await Console.In.ReadLineAsync(token);
            if (string.IsNullOrWhiteSpace(key))
            {
                Console.Error.WriteLine("Fournir la clé de la source sur l’entrée standard.");
                return 2;
            }

            await new SnapshotStore(dataSource).WithdrawAsync(
                withdrawalSource == "hatvp-bodacc" ? BodaccMandates.Source : withdrawalSource, scope, key, token);
        }

        return 0;
    }

    internal static void Configure(IHostApplicationBuilder builder, string service, int maxPoolSize, bool prepareReads = false)
    {
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(ConnectionString(builder.Configuration, maxPoolSize, prepareReads)));
        IdentityJobs.Register(builder.Services, builder.Configuration);
        builder.Services.AddSingleton<PostgreSqlMigrator>();
        builder.Services.AddSingleton<JournalRecovery>();
        builder.Services.AddSingleton(JorfStock.Journal);
        builder.Services.AddSingleton(JorfAttributions.Journal);
        builder.Services.AddSingleton(PublicContracts.Journal);
        builder.Services.AddSingleton(DocumentaryReviewImport.CadaJournal);
        builder.Services.AddSingleton(DocumentaryReviewImport.WikidataJournal);
        builder.Services.AddHttpClient(nameof(LunaResponses), http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers()
            .AddTypedClient((http, services) => new DocumentExtraction(services.GetRequiredService<NpgsqlDataSource>(),
                LunaResponses.Create(http, services.GetRequiredService<IConfiguration>())));
        Telemetry.Configure(builder, service);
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
