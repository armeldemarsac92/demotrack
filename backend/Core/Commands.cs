namespace Demotrack.Core;

internal static class Commands
{
    // « withdraw » existe aussi dans l'ancien moteur, avec deux arguments au lieu de trois.
    internal static bool Handles(string[] args) => args is ["init"];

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
        Console.WriteLine("La base est prête.");
        return 0;
    }
}
