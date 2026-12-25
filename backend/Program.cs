using Demotrack.Canonical;

if (Demotrack.Core.Commands.Handles(args))
    return await Demotrack.Core.Commands.RunAsync(args);

if (args is ["canonical", .. var canonicalArgs])
    return await CanonicalHost.RunAsync(canonicalArgs);

Console.Error.WriteLine("Commandes : fetch, build, withdraw, override, serve. Voir README.md.");
return 2;
