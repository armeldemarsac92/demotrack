using Demotrack.Core.Api;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Llm;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core;

internal static class Commands
{
    internal static bool Handles(string[] args) => args is ["init"] or ["serve"] or ["fetch"] or ["fetch", _]
        or ["build"] or ["build", "précédent"] or ["build", "forcer", _]
        or ["withdraw", _, _, _] or ["override", "réunir" or "séparer", _, _, _];

    internal static async Task<int> RunAsync(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, pressed) =>
        {
            pressed.Cancel = true;
            stop.Cancel();
        };
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        await using var database = Database.Open(configuration);
        await Database.PrepareAsync(database, stop.Token);
        return args switch
        {
            ["fetch", .. var source] => await FetchAsync(database, configuration, source.FirstOrDefault(), stop.Token),
            ["serve"] => await ServeAsync(database, stop.Token),
            ["withdraw", var source, var key, var reason] => await WithdrawAsync(database, source, key, reason, stop.Token),
            ["override", var decision, var first, var second, var reason] => await OverrideAsync(database, decision, first, second, reason, stop.Token),
            ["build", .. var choice] => await BuildAsync(database, configuration, choice, stop.Token),
            _ => Ready()
        };
    }

    private static int Ready()
    {
        Console.WriteLine("La base est prête.");
        return 0;
    }

    private static async Task<int> FetchAsync(NpgsqlDataSource database, IConfiguration configuration, string? source, CancellationToken token)
    {
        var chosen = Registry.Sources.Where(s => source is null || s.Name == source).ToArray();
        var asks = source is null or "llm";
        if (chosen.Length == 0 && !asks)
        {
            Console.Error.WriteLine($"Source inconnue : {source}. Sources : {string.Join(", ", Registry.Sources.Select(s => s.Name).Append("llm"))}.");
            return 2;
        }
        using var client = Fetcher.Client(configuration);
        var files = FileStore.Open(configuration);
        var results = await new Fetcher(database, files, client, TimeProvider.System).RunAsync(chosen, force: source is not null, token);
        foreach (var result in results)
            Console.WriteLine($"{result.Source} : {result.New} nouveau(x), {result.Unchanged} inchangé(s)" + (result.Error is null ? "." : $". ÉCHEC : {result.Error}"));
        var readings = await new Reader(database, files).RunAsync(chosen, token);
        foreach (var reading in readings)
            Console.WriteLine($"{reading.Source} : {reading.Documents} fichier(s) lu(s). {string.Join(", ", reading.Counts.Select(c => $"{c.Key} {c.Value}"))}"
                + (reading.Error is null ? "" : $". ÉCHEC : {reading.Error}"));
        if (asks && OpenAi.Create(client, configuration) is { } llm)
            foreach (var asked in await Night.AskAsync(database, files, Registry.Sources, llm, TimeProvider.System, token))
                Console.WriteLine(asked.Report());
        else if (source == "llm")
            Console.WriteLine("LLM : aucune clé, rien n'est envoyé.");
        if (asks || chosen.Any(s => s.Asks))
            Console.Write(await JorfActs.WorkloadAsync(database, token));
        return results.Any(r => r.Error is not null) || readings.Any(r => r.Error is not null) ? 1 : 0;
    }

    private static async Task<int> ServeAsync(NpgsqlDataSource database, CancellationToken token)
    {
        await using var server = Server.Create([], database, Registry.Sources, TimeProvider.System);
        await server.RunAsync(token);
        return 0;
    }

    private static async Task<int> WithdrawAsync(NpgsqlDataSource database, string source, string key, string reason, CancellationToken token)
    {
        var removed = await Withdrawals.WithdrawAsync(database, source, key, reason, DateTimeOffset.UtcNow, token);
        Console.WriteLine(removed == 0
            ? "Retrait enregistré. Cette clé n'était pas en ligne : vérifier la source et la clé."
            : $"Retrait enregistré. {removed} ligne(s) retirée(s) du site.");
        return 0;
    }

    private static async Task<int> OverrideAsync(NpgsqlDataSource database, string decision, string first, string second, string reason, CancellationToken token)
    {
        if (!Guid.TryParse(first, out var one) || !Guid.TryParse(second, out var two))
        {
            Console.Error.WriteLine("Usage : override <réunir|séparer> <mention> <mention> <motif>");
            return 2;
        }
        await Overrides.SaveAsync(database, decision, one, two, Environment.UserName, reason, DateTimeOffset.UtcNow, token);
        Console.WriteLine("Décision enregistrée. Elle s'applique au prochain calcul.");
        return 0;
    }

    private static async Task<int> BuildAsync(NpgsqlDataSource database, IConfiguration configuration, string[] choice, CancellationToken token)
    {
        var builder = new Builder(database, FileStore.Open(configuration), TimeProvider.System)
        {
            Step = step => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {step}"), Report = Console.WriteLine,
            Pairs = Golden.Read(configuration, "Golden", "paires-journal-officiel.md"),
            Checked = Golden.Read(configuration, "Attachments", "rattachements-organismes.md"),
            Expected = Golden.Read(configuration, "Appointments", "nominations.csv")
        };
        try
        {
            if (choice is ["précédent"])
            {
                await builder.RestoreAsync(token);
                Console.WriteLine("La version précédente est en ligne.");
            }
            else
                Console.WriteLine($"Le calcul {await builder.RunAsync(token, choice.ElementAtOrDefault(1))} est en ligne.");
            return 0;
        }
        catch (Exception failure) when (failure is BuildInProgressException or BuildBlockedException or InvalidOperationException)
        {
            Console.Error.WriteLine(failure is BuildBlockedException
                ? $"Publication bloquée. {failure.Message} Pour publier quand même : build forcer <motif>." : failure.Message);
            return 1;
        }
    }
}
