if (Demotrack.Core.Commands.Handles(args))
    return await Demotrack.Core.Commands.RunAsync(args);

Console.Error.WriteLine("Commandes : init, fetch, build, withdraw, override, serve. Voir README.md.");
return 2;
