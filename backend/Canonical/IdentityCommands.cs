using System.Text.Json;
using Demotrack.Canonical.Knowledge;

namespace Demotrack.Canonical;

internal static class IdentityCommands
{
    internal static async Task<int> ExecuteAsync(string[] args, IServiceProvider services, CancellationToken token)
    {
        try
        {
            if (args is ["identity", "audit"])
            {
                var page = await services.GetRequiredService<IdentityCandidateAudit>().AuditAsync(token);
                Console.WriteLine(JsonSerializer.Serialize(page));
                return 0;
            }

            if (args is ["identity", "reconcile"])
            {
                var result = await services.GetRequiredService<IdentityOperations>().ReconcileAsync(token);
                Console.WriteLine(JsonSerializer.Serialize(result));
                return 0;
            }

            if (args is not (["identity", "revoke" or "restore"] or ["identity", "revoke" or "restore", _]))
                return 2;

            var exclusions = services.GetRequiredService<IdentityExclusions>();
            var restore = args[1] == "restore";
            var count = args.Length == 2
                ? await exclusions.ApplyAsync(restore, Console.In, token)
                : await exclusions.ApplyAsync(restore, args[2], token);
            Console.WriteLine(restore ? $"{count} exclusions levées." : $"{count} exclusions ajoutées.");
            return count == 0 && args.Length == 3 ? 1 : 0;
        }
        catch (InvalidDataException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Opération sur les identités interrompue ({error.GetType().Name}).");
            return 1;
        }
    }
}
