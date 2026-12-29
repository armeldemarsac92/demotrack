using System.Diagnostics;
using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Llm;
using Demotrack.Core.Reading;
using Npgsql;

namespace Demotrack.Core;

// Collecte puis calcul, une fois par nuit. Un redémarrage ne relance pas une nuit déjà faite.
internal sealed class Night(NpgsqlDataSource database, FileStore files, HttpClient client, IReadOnlyList<Source> sources, TimeProvider clock,
    TimeOnly at, ILogger<Night> logger) : BackgroundService
{
    internal string? Pairs { get; init; }
    internal string? Checked { get; init; }
    internal string? Expected { get; init; }
    internal IBatchProvider? Llm { get; init; }

    private static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
            try
            {
                if (await IsDueAsync(stoppingToken))
                    await RunAsync(stoppingToken);
            }
            catch (Exception failure) when (!stoppingToken.IsCancellationRequested)
            {
                // L'échec est aussi enregistré dans core.build. Le service continue et réessaie la nuit suivante.
                logger.LogError(failure, "La nuit a échoué.");
            }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // L'heure prévue la plus récente, à Paris, été comme hiver.
    internal DateTimeOffset LastPlanned()
    {
        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Paris);
        var day = DateOnly.FromDateTime(now.DateTime);
        var planned = day.ToDateTime(at);
        if (planned > now.DateTime)
            planned = planned.AddDays(-1);
        return new(planned, Paris.GetUtcOffset(planned));
    }

    // Une nuit est faite dès qu'un calcul est arrivé à son terme, même bloqué ou en échec.
    // Un calcul coupé par un redémarrage est repris, sauf si un autre programme le mène encore.
    internal async Task<bool> IsDueAsync(CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var last = await db.QuerySingleOrDefaultAsync<(DateTime Started, string State)?>(new CommandDefinition(
            "SELECT started_at, state FROM core.build ORDER BY id DESC LIMIT 1", cancellationToken: token));
        return last is null || last.Value.Started < LastPlanned().UtcDateTime
            || last.Value.State == "en cours" && !await Builder.IsRunningAsync(db, token);
    }

    internal async Task RunAsync(CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        foreach (var result in await new Fetcher(database, files, client, clock).RunAsync(sources, force: false, token))
            logger.Log(result.Error is null ? LogLevel.Information : LogLevel.Error,
                "Collecte {Source} : {New} nouveau(x), {Unchanged} inchangé(s). {Error}", result.Source, result.New, result.Unchanged, result.Error);
        foreach (var result in await new Reader(database, files).RunAsync(sources, token))
            logger.Log(result.Error is null ? LogLevel.Information : LogLevel.Error,
                "Lecture {Source} : {Documents} fichier(s). {Error}", result.Source, result.Documents, result.Error);
        // Les réponses arrivent en un jour au plus : le calcul se sert de celles qui sont là, et se passe des autres.
        if (Llm is not null)
            try
            {
                foreach (var asked in await AskAsync(database, files, sources, Llm, clock, token))
                    logger.LogInformation("{Report}", asked.Report());
            }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                logger.LogError(failure, "Les questions au LLM ont échoué.");
            }
        var builder = new Builder(database, files, clock)
        {
            Report = report => logger.LogInformation("{Report}", report), Pairs = Pairs, Checked = Checked, Expected = Expected
        };
        await builder.RunAsync(token);
        logger.LogInformation("Nuit terminée en {Duration}.", watch.Elapsed);
    }

    // Relève les réponses, relit les textes qui les attendaient, puis demande ce qui manque : les organismes, puis les textes.
    internal static async Task<Asked[]> AskAsync(NpgsqlDataSource database, FileStore files, IEnumerable<Source> sources, IBatchProvider llm, TimeProvider clock,
        CancellationToken token)
    {
        var batches = new Batches(database, llm, clock);
        await batches.CollectAsync(token);
        var reader = new Reader(database, files) { Again = true };
        var failures = (await reader.RunAsync(sources.Where(s => s.Asks), token)).Where(r => r.Error is not null).Select(r => $"{r.Source} : {r.Error}").ToArray();
        Asked[] asked = [await Sectors.AskAsync(database, llm, clock, token), await batches.AskAsync(reader.Missing, token)];
        // Une source illisible n'empêche pas de poser les questions des autres.
        return failures.Length == 0 ? asked : throw new InvalidOperationException(string.Join(" ; ", failures));
    }
}
