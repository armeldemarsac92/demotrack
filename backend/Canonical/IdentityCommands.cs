using System.Text.Json;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical;

internal static class IdentityCommands
{
    internal static async Task<int> ExecuteAsync(string[] args, NpgsqlDataSource dataSource, CancellationToken token)
    {
        try
        {
            if (args is ["identity", "audit"])
            {
                var page = await new IdentityCandidateAudit(dataSource).AuditAsync(token);
                Console.WriteLine(JsonSerializer.Serialize(page));
                return 0;
            }

            if (args is ["identity", "reconcile"])
            {
                var result = await new IdentityOperations(dataSource).ReconcileAsync(token);
                Console.WriteLine(JsonSerializer.Serialize(result));
                return 0;
            }

            if (args is not (["identity", "revoke" or "restore"] or ["identity", "revoke" or "restore", _]))
                return 2;

            var exclusions = new IdentityExclusions(dataSource);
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

    internal static async Task<string> AuditAsync(IServiceProvider services, CancellationToken token)
    {
        var page = await new IdentityCandidateAudit(services.GetRequiredService<NpgsqlDataSource>()).AuditAsync(token, scheduled: true);
        if (page.Reviewed == 0)
            return "idle";
        services.GetRequiredService<ILogger<IdentityCandidateAudit>>().LogInformation(
            "Audit de {Reviewed} identités, {Candidates} avec pistes, {Overflow} dépassements, suite {HasMore}",
            page.Reviewed, page.Candidates, page.Overflow, page.HasMore);
        return page.HasMore ? "more" : "idle";
    }

    internal static async Task<string> ReconcileAsync(IServiceProvider services, CancellationToken token)
    {
        var result = await new IdentityOperations(services.GetRequiredService<NpgsqlDataSource>()).ReconcileAsync(token, scheduled: true);
        services.GetRequiredService<ILogger<IdentityOperations>>().LogInformation(
            "Réexamen des identités sur {Sources} sources à identifiants, {Offices} fonctions et {Holders} noms, modification {Changed}",
            result.ProviderSources, result.Offices, result.HolderNames, result.Changed);
        return "idle";
    }
}
