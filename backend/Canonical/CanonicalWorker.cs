using System.Globalization;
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
        worker.Services.AddHostedService(provider => provider.GetRequiredService<JournalRecovery>());
        // Local projections of admitted events must finish even when external collection is disabled.
        worker.Services.AddHostedService<RegistryFollowup>();
        var syncEnabled = worker.Configuration.GetValue("Sync:Enabled", true);
        if (syncEnabled && worker.Configuration.GetValue("Sync:Sources:entreprises", true))
        {
            CanonicalHost.RegisterLegalUnits(worker.Services);
            worker.Services.AddHostedService(provider => provider.GetRequiredService<LegalUnitEnrichment>());
        }
        var enabled = syncEnabled ? EnabledSchedules(worker.Configuration) : [];
        worker.Services.AddTransient(provider => JorfReading.BatchSource(provider.GetRequiredService<NpgsqlDataSource>(),
            provider.GetRequiredService<IConfiguration>()));
        if (enabled.Length > 0 || FollowBatches(worker.Configuration))
        {
            CanonicalHost.RegisterImports(worker.Services, enabled.Select(schedule => schedule.Source));
            worker.Services.AddSingleton(enabled);
            worker.Services.AddHostedService<SnapshotCollection>();
        }

        using var host = worker.Build();
        await CanonicalHost.InitializeDatabaseAsync(host.Services, CancellationToken.None);
        await HatvpParliamentChecks.RecheckAsync(host.Services.GetRequiredService<NpgsqlDataSource>(),
            "startup_recheck", CancellationToken.None);
        var recovery = host.Services.GetRequiredService<JournalRecovery>();
        await host.RunAsync();
        return recovery.ExecuteTask is { IsFaulted: true } ? 1 : 0;
    }

    private static bool FollowBatches(IConfiguration config) =>
        config.GetValue("Canonical:Enrichment:Enabled", true) &&
        !string.IsNullOrWhiteSpace(config["Canonical:DocumentAnalysis:ProjectId"]);

    internal sealed record CollectionSchedule(string Source, string MappingVersion, TimeSpan Interval,
        bool? Enabled = null,
        Func<IServiceProvider, DateTimeOffset, CancellationToken, Task<(TimeSpan Delay, string? Outcome)>>? Collect = null);

    internal static CollectionSchedule[] EnabledSchedules(IConfiguration configuration)
    {
        CollectionSchedule[] schedules =
        [
            new(HatvpConnector.Source, HatvpObservations.MappingVersion, TimeSpan.FromDays(1)),
            new(HatvpParliamentChecks.Source, "", TimeSpan.FromHours(1)),
            new(HatvpMunicipalChecks.Source, "", TimeSpan.FromMinutes(15)),
            new(BodaccMandates.Source, "", TimeSpan.FromHours(1)),
            new(LobbyingConnector.Source, LobbyingPeopleObservations.MappingVersion, TimeSpan.FromDays(1)),
            new(DilaConnector.Source, DilaObservations.MappingVersion, TimeSpan.FromDays(1)),
            new(JorfConnector.Source, JorfStock.MappingVersion, TimeSpan.FromDays(1), JorfStock.IsEnabled(configuration),
                (services, now, token) => services.GetRequiredService<JorfStock>().CollectAsync(configuration, now, token)),
            new(AssembleeConnector.Source, AssembleeObservations.MappingVersion, TimeSpan.FromHours(12)),
            new(AssembleeConnector.ArchiveSource,
                AssembleeObservations.ArchiveVersion(Path.GetFileName(AssembleeConnector.ArchiveUrl)), TimeSpan.FromDays(7)),
            new(AssembleeVotes.Source, Path.GetFileName(AssembleeConnector.VotesUrl) + ":", TimeSpan.FromHours(12)),
            new(AmendmentsConnector.AssembleeSource, Path.GetFileName(AmendmentsConnector.AssembleeUrl) + ":", TimeSpan.FromHours(12)),
            new(SenatConnector.Source, SenatObservations.MappingVersion, TimeSpan.FromHours(12)),
            new(SenatVotes.Source, "dosleg.sql:", TimeSpan.FromHours(12)),
            new(AmendmentsConnector.SenatSource, Path.GetFileName(AmendmentsConnector.SenatUrl) + ":", TimeSpan.FromHours(12)),
            new(SenatAgasConnector.Source, "", TimeSpan.FromDays(1)),
            new(DecpConnector.Source, "", TimeSpan.FromDays(1))
        ];
        return schedules.Where(schedule =>
        {
            if (schedule.Enabled is { } enabled)
                return enabled;
            if (schedule.Source == SenatAgasConnector.Source && !configuration.GetValue<bool>(SenatAgasConnector.EnabledKey))
                return false;
            return configuration.GetValue($"Sync:Sources:{schedule.Source}",
                schedule.Source == BodaccMandates.Source
                    ? configuration.GetValue("Sync:Sources:hatvp-bodacc", configuration.GetValue("Sync:Sources:hatvp", true))
                    : schedule.Source is not (HatvpParliamentChecks.Source or HatvpMunicipalChecks.Source) || configuration.GetValue("Sync:Sources:hatvp", true));
        }).ToArray();
    }

    internal sealed class SnapshotCollection(CollectionSchedule[] schedules, IServiceProvider services, NpgsqlDataSource dataSource,
        TimeProvider clock, ILogger<SnapshotCollection> logger) : BackgroundService
    {
        private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

        private long checkedSenate;
        private DateTimeOffset nextReview;

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var tasks = schedules.Select(s => RunAsync(s.Source, s.Interval, t => RunOnceAsync(s, t), stoppingToken)).ToList();
            var config = services.GetRequiredService<IConfiguration>();
            if (FollowBatches(config))
                tasks.Add(RunAsync("document-batches", TimeSpan.FromSeconds(15), async token =>
                {
                    var extraction = services.GetRequiredService<DocumentExtraction>();
                    foreach (var result in await extraction.FollowAsync(services.GetServices<DocumentBatchSource>(), token, logger))
                        logger.LogInformation("Lecture différée {BatchId} {Revision} {Outcome}", result.BatchId, result.Revision, result.Outcome);
                    return TimeSpan.FromSeconds(15);
                }, stoppingToken));
            return Task.WhenAll(tasks);
        }

        private async Task RunAsync(string source, TimeSpan interval, Func<CancellationToken, Task<TimeSpan>> run,
            CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = interval < RetryInterval ? interval : RetryInterval;
                try
                {
                    delay = await run(stoppingToken);
                }
                catch (HatvpRateLimitedException error) when (!stoppingToken.IsCancellationRequested)
                {
                    delay = error.RetryAfter < interval ? error.RetryAfter : interval;
                    logger.LogWarning("Collecte {Source} différée de {RetryAfter}", source, error.RetryAfter);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Collecte {Source} interrompue ({ExceptionType})", source, error.GetType().Name);
                }
                // A configured cadence can exceed a single .NET timer.
                while (delay > MaxTimerDelay)
                {
                    await Task.Delay(MaxTimerDelay, clock, stoppingToken);
                    delay -= MaxTimerDelay;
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
            await services.GetRequiredService<JournalRecovery>().RecoverAsync(schedule.Source, token);
            if (schedule.Collect is { } collect)
            {
                var (delay, outcome) = await collect(services, clock.GetUtcNow(), token);
                if (outcome is not null)
                    logger.LogInformation("Collecte {Source} {Outcome}", schedule.Source, outcome);
                return delay;
            }
            if (schedule.Source == DecpConnector.Source)
                return await CollectDecpAsync(schedule, token);
            if (schedule.Source == SenatAgasConnector.Source)
                return await ReviewAsync(schedule, token);
            if (schedule.Source == BodaccMandates.Source)
            {
                var size = services.GetRequiredService<IConfiguration>().GetValue("Sync:HatvpBodaccBatchSize", 12);
                await services.GetRequiredService<BodaccMandates>().RunAsync(size, token);
                return schedule.Interval;
            }
            if (schedule.Source == HatvpMunicipalChecks.Source)
            {
                await services.GetRequiredService<HatvpMunicipalChecks>().CollectAsync(token);
                return schedule.Interval;
            }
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

        private async Task<TimeSpan> CollectDecpAsync(CollectionSchedule schedule, CancellationToken token)
        {
            Dictionary<string, DecpReceipt> receipts;
            HashSet<string> withdrawals;
            var source = schedule.Source;
            await using (var connection = await dataSource.OpenConnectionAsync(token))
            {
                await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
                using var state = await connection.QueryMultipleAsync(new CommandDefinition("""
                    SELECT batch.publication_scope AS "Month", batch.id AS "BatchId", document.url AS "Url",
                           document.provider_updated_at AS "ProviderUpdatedAt",
                           CASE WHEN batch.last_confirmed_at IS NOT NULL
                                THEN greatest(batch.accepted_at, batch.last_confirmed_at) END AS "LastConfirmation"
                    FROM ingestion.source_scope AS current
                    JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                        = (current.source, current.scope, current.revision)
                    JOIN ingestion.document AS document ON document.id = batch.document_id
                    WHERE current.source = @source AND current.scope ~ '^[0-9]{4}-(0[1-9]|1[0-2])$'
                      AND document.external_id = 'archive:decp:' || current.scope;

                    SELECT external_id FROM ingestion.withdrawal WHERE source = @source AND scope = 'document';
                    """, new { source }, transaction, cancellationToken: token));
                receipts = (await state.ReadAsync<DecpReceipt>()).ToDictionary(receipt => receipt.Month, StringComparer.Ordinal);
                withdrawals = (await state.ReadAsync<string>()).ToHashSet(StringComparer.Ordinal);
                await transaction.CommitAsync(token);
            }

            var now = clock.GetUtcNow();
            if (receipts.Values.Max(receipt => receipt.LastConfirmation) is { } lastConfirmation)
            {
                var untilDue = lastConfirmation + schedule.Interval - now.UtcDateTime;
                if (untilDue > TimeSpan.Zero)
                    return untilDue;
            }

            var editions = await services.GetRequiredService<DecpConnector>().ReadEditionsAsync(
                DateOnly.FromDateTime(now.UtcDateTime), receipts.Keys.Select(month => $"decp-{month}.json").ToArray(),
                token, tolerateUnavailable: true);
            Guid? confirmedBatch = null;
            var failed = false;
            foreach (var edition in editions)
            {
                receipts.TryGetValue(edition.Month, out var current);
                if (withdrawals.Contains($"archive:decp:{edition.Month}") || withdrawals.Contains(edition.Url))
                {
                    confirmedBatch = current?.BatchId ?? confirmedBatch;
                    continue;
                }

                const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
                if (!edition.Available || !DateTimeOffset.TryParse(edition.PublishedAt, CultureInfo.InvariantCulture, styles, out var updatedAt))
                {
                    failed = true;
                    logger.LogWarning("Édition DECP {Month} indisponible dans le catalogue", edition.Month);
                    continue;
                }

                if (current?.ProviderUpdatedAt > updatedAt.UtcDateTime)
                {
                    failed = true;
                    logger.LogWarning("Édition DECP {Month} antérieure au mois conservé", edition.Month);
                    continue;
                }

                if (current?.Url == edition.Url && current.ProviderUpdatedAt == updatedAt.UtcDateTime)
                {
                    confirmedBatch = current.BatchId;
                    continue;
                }

                try
                {
                    var result = await CanonicalHost.ImportAsync(services, source, token, contractPeriod: edition.Month);
                    confirmedBatch = result?.BatchId ?? confirmedBatch;
                    failed |= result?.Outcome is not ("accepted" or "unchanged" or "withdrawn");
                    logger.LogInformation("Collecte DECP {Month} {Outcome}", edition.Month, result?.Outcome);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    failed = true;
                    logger.LogWarning("Collecte DECP {Month} interrompue ({ExceptionType})", edition.Month, error.GetType().Name);
                }
            }

            if (failed)
                return RetryInterval < schedule.Interval ? RetryInterval : schedule.Interval;

            if (confirmedBatch is { } batchId)
            {
                await using var connection = await dataSource.OpenConnectionAsync(token);
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE ingestion.batch AS batch SET last_confirmed_at = @checkedAt
                    FROM ingestion.source_scope AS current
                    WHERE batch.id = @batchId AND (batch.source, batch.publication_scope, batch.revision)
                        = (current.source, current.scope, current.revision)
                      AND (last_confirmed_at IS NULL OR last_confirmed_at < @checkedAt)
                    """, new { batchId, checkedAt = clock.GetUtcNow() }, cancellationToken: token));
            }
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
        private sealed record DecpReceipt(string Month, Guid BatchId, string Url, DateTime? ProviderUpdatedAt, DateTime? LastConfirmation);
    }
}
