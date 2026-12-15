using Dapper;
using Demotrack.Canonical.Ingestion;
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
            CanonicalHost.RegisterLegalUnits(worker.Services);
            worker.Services.AddHostedService(provider => provider.GetRequiredService<LegalUnitEnrichment>());
        }
        if (syncEnabled)
        {
            CollectionSchedule[] schedules =
            [
                new(HatvpConnector.Source, HatvpObservations.MappingVersion, TimeSpan.FromDays(1)),
                new(HatvpParliamentChecks.Source, "", TimeSpan.FromHours(1)),
                new(LobbyingConnector.Source, LobbyingPeopleObservations.MappingVersion, TimeSpan.FromDays(1)),
                new(DilaConnector.Source, DilaObservations.MappingVersion, TimeSpan.FromDays(1)),
                new(AssembleeConnector.Source, AssembleeObservations.MappingVersion, TimeSpan.FromHours(12)),
                new(AssembleeConnector.ArchiveSource,
                    AssembleeObservations.ArchiveVersion(Path.GetFileName(AssembleeConnector.ArchiveUrl)), TimeSpan.FromDays(7)),
                new(AssembleeVotes.Source, Path.GetFileName(AssembleeConnector.VotesUrl) + ":", TimeSpan.FromHours(12)),
                new(AmendmentsConnector.AssembleeSource, Path.GetFileName(AmendmentsConnector.AssembleeUrl) + ":", TimeSpan.FromHours(12)),
                new(SenatConnector.Source, SenatObservations.MappingVersion, TimeSpan.FromHours(12)),
                new(SenatVotes.Source, "dosleg.sql:", TimeSpan.FromHours(12)),
                new(AmendmentsConnector.SenatSource, Path.GetFileName(AmendmentsConnector.SenatUrl) + ":", TimeSpan.FromHours(12)),
                new(SenatAgasConnector.Source, "", TimeSpan.FromDays(1))
            ];
            var enabled = schedules.Where(schedule =>
                (schedule.Source != SenatAgasConnector.Source || worker.Configuration.GetValue<bool>(SenatAgasConnector.EnabledKey)) &&
                worker.Configuration.GetValue($"Sync:Sources:{schedule.Source}",
                    schedule.Source != HatvpParliamentChecks.Source || worker.Configuration.GetValue("Sync:Sources:hatvp", true))).ToArray();
            if (enabled.Length > 0)
            {
                CanonicalHost.RegisterImports(worker.Services, enabled.Select(schedule => schedule.Source));
                worker.Services.AddSingleton(enabled);
                worker.Services.AddHostedService<SnapshotCollection>();
            }
        }

        using var host = worker.Build();
        await host.Services.GetRequiredService<PostgreSqlMigrator>().ApplyAsync(CancellationToken.None);
        await HatvpParliamentChecks.RecheckAsync(host.Services.GetRequiredService<NpgsqlDataSource>(),
            "startup_recheck", CancellationToken.None);
        await host.RunAsync();
        return 0;
    }

    internal sealed record CollectionSchedule(string Source, string MappingVersion, TimeSpan Interval);

    internal sealed class SnapshotCollection(CollectionSchedule[] schedules, IServiceProvider services, NpgsqlDataSource dataSource,
        TimeProvider clock, ILogger<SnapshotCollection> logger) : BackgroundService
    {
        private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);

        private long checkedSenate;
        private DateTimeOffset nextReview;

        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.WhenAll(schedules.Select(schedule => RunAsync(schedule, stoppingToken)));

        private async Task RunAsync(CollectionSchedule schedule, CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = RetryInterval;
                try
                {
                    delay = await RunOnceAsync(schedule, stoppingToken);
                }
                catch (HatvpRateLimitedException error) when (!stoppingToken.IsCancellationRequested)
                {
                    delay = error.RetryAfter < schedule.Interval ? error.RetryAfter : schedule.Interval;
                    logger.LogWarning("Collecte {Source} différée de {RetryAfter}", schedule.Source, error.RetryAfter);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Collecte {Source} interrompue ({ExceptionType})", schedule.Source, error.GetType().Name);
                }
                await Task.Delay(delay, clock, stoppingToken);
            }
        }

        internal async Task<TimeSpan> RunOnceAsync(CollectionSchedule schedule, CancellationToken token)
        {
            var delay = await CollectAsync(schedule, token);
            if (schedule.Source != HatvpConnector.Source ||
                !services.GetRequiredService<IConfiguration>().GetSection(HatvpDeclarationFields.Authorizations).Exists())
                return delay;

            var outcome = await HatvpDeclarationFields.EnrichAsync(services, token);
            logger.LogInformation("Lecture HATVP {Outcome}", outcome);
            var poll = outcome == "waiting" ? TimeSpan.FromSeconds(15) : RetryInterval;
            return poll < delay ? poll : delay;
        }

        private async Task<TimeSpan> CollectAsync(CollectionSchedule schedule, CancellationToken token)
        {
            if (schedule.Source == SenatAgasConnector.Source)
                return await ReviewAsync(schedule, token);
            if (schedule.Source == HatvpParliamentChecks.Source)
            {
                var configuration = services.GetRequiredService<IConfiguration>();
                var limit = Math.Clamp(configuration.GetValue("Sync:HatvpParliamentBatchSize", HatvpParliamentChecks.DefaultBatchSize),
                    1, HatvpParliamentChecks.BatchLimit);
                var batches = Math.Clamp(configuration.GetValue("Sync:HatvpParliamentBatchesPerRun", 1),
                    1, HatvpParliamentChecks.MaxBatches);
                await services.GetRequiredService<HatvpParliamentChecks>().CollectAsync(limit, batches, token, scheduled: true);
                return schedule.Interval;
            }

            int? year = schedule.Source is AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource
                ? clock.GetUtcNow().Year : null;
            var scope = year is { } amendmentYear ? ParliamentAmendments.Scope(amendmentYear) : "";
            var current = await LatestEditionAsync(schedule.Source, scope, token);
            DateTimeOffset? modifiedSince = null;
            if (current is { Withdrawn: false } && current.Version.StartsWith(schedule.MappingVersion, StringComparison.Ordinal) &&
                (schedule.Source != AmendmentsConnector.SenatSource ||
                 current.Version.EndsWith(ParliamentAmendments.SenatVersionSuffix, StringComparison.Ordinal)))
            {
                var untilDue = current.LastAcquisition + schedule.Interval - clock.GetUtcNow().UtcDateTime;
                if (untilDue > TimeSpan.Zero)
                    return untilDue;

                if (schedule.Source == DilaConnector.Source && current.ProviderUpdatedAt is { } updatedAt)
                    modifiedSince = new DateTimeOffset(updatedAt, TimeSpan.Zero);
            }

            var result = await CanonicalHost.ImportAsync(services, schedule.Source, token, modifiedSince, amendmentYear: year);
            logger.LogInformation("Collecte {Source} {Outcome}", schedule.Source, result?.Outcome ?? "unchanged");
            return schedule.Interval;
        }

        private async Task<TimeSpan> ReviewAsync(CollectionSchedule schedule, CancellationToken token)
        {
            // Poll the local receipt, never the PDFs, while the reference is being renewed.
            var poll = TimeSpan.FromSeconds(15);
            await using var connection = await dataSource.OpenConnectionAsync(token);
            var (revision, accepted) = await connection.QuerySingleOrDefaultAsync<(long, DateTime?)>(new CommandDefinition("""
                SELECT senate.revision, (
                    SELECT max(review.accepted_at)
                    FROM ingestion.senat_agas_edition AS edition
                    JOIN ingestion.batch AS review ON review.id = edition.batch_id
                    WHERE edition.senate_batch_id = senate.id)
                FROM ingestion.source AS active
                JOIN knowledge.source_projection AS projected ON (projected.source, projected.revision) = (active.key, active.revision)
                JOIN ingestion.batch AS senate ON (senate.source, senate.revision) = (active.key, active.revision)
                WHERE active.key = 'senat' AND NOT EXISTS (
                    SELECT FROM ingestion.withdrawn_document WHERE id = senate.document_id)
                """, cancellationToken: token));
            await connection.CloseAsync();

            var now = clock.GetUtcNow();
            if (revision == 0 || (checkedSenate == revision ? nextReview > now : accepted + schedule.Interval > now.UtcDateTime))
                return poll;

            var result = await CanonicalHost.ImportAsync(services, schedule.Source, token);
            checkedSenate = revision;
            nextReview = clock.GetUtcNow() + (result?.Outcome == "waiting" ? RetryInterval : schedule.Interval);
            logger.LogInformation("Collecte {Source} {Outcome}", schedule.Source, result?.Outcome);
            return poll;
        }

        private async Task<Edition?> LatestEditionAsync(string source, string scope, CancellationToken token)
        {
            await using var connection = await dataSource.OpenConnectionAsync(token);
            return await connection.QuerySingleOrDefaultAsync<Edition>(new CommandDefinition("""
                SELECT document.version AS "Version", greatest(batch.accepted_at, batch.last_confirmed_at) AS "LastAcquisition",
                       document.provider_updated_at AS "ProviderUpdatedAt",
                       EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = document.id) AS "Withdrawn"
                FROM ingestion.batch AS batch
                JOIN ingestion.document AS document ON document.id = batch.document_id
                WHERE batch.source = @source AND batch.publication_scope = @scope
                ORDER BY batch.revision DESC LIMIT 1
                """, new { source, scope }, cancellationToken: token));
        }

        private sealed record Edition(string Version, DateTime LastAcquisition, DateTime? ProviderUpdatedAt, bool Withdrawn);
    }
}
