using System.Text;
using Demotrack.Graph;
using Demotrack.Ingestion;

namespace Demotrack.Workers;

internal sealed class HatvpMunicipalRegistryWorker(
    GraphStore graph, HatvpMunicipalRegistryConnector registry, TimeProvider clock,
    ILogger<HatvpMunicipalRegistryWorker> logger)
{
    private const int BatchSize = 12;

    public async Task<bool> RunAsync(CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.hatvp_municipal_registry.check");
        var due = await graph.HatvpMunicipalMandatesDueAsync(BatchSize + 1, clock.GetUtcNow().ToString("O"), token);
        if (due.Length == 0) return false;

        var references = await registry.ReadReferencesAsync(token);
        var corroborated = 0;
        foreach (var group in due.Take(BatchSize).GroupBy(mandate => mandate.Code))
        {
            var started = clock.GetUtcNow();
            var observationDay = DateOnly.FromDateTime(started.UtcDateTime);
            var code = group.Key;
            var archive = references.Archive.GetValueOrDefault(code);
            var geography = references.Geography.GetValueOrDefault(code);
            var archivedName = NameKey(archive?.Name);
            var matches = group.Where(mandate => archivedName.Length > 0 && geography is not null
                && NameKey(geography.Name) == archivedName && NameKey(WithoutDepartment(mandate.Name, code)) == archivedName
                && mandate.StartsOn >= HatvpMunicipalRegistryConnector.ArchiveDate && mandate.StartsOn <= observationDay)
                .ToHashSet();
            BiographyOrganizationAttestation? attestation = null;
            if (archive is not null && geography is not null && matches.Count > 0)
            {
                var current = await registry.ReadCurrentAsync(code, token);
                if (current is not null && current.Siren == archive.Siren && NameKey(current.Name) == archivedName)
                {
                    attestation = new BiographyOrganizationAttestation(archive.Siren,
                        [archive.Evidence, geography.Evidence, current.Evidence]);
                }
            }

            var finished = clock.GetUtcNow();
            foreach (var mandate in group)
            {
                var confirmed = matches.Contains(mandate) ? attestation : null;
                await graph.RecordHatvpMunicipalCheckAsync(mandate, confirmed, started, finished, token);
                if (confirmed is not null) corroborated++;
            }
        }

        activity?.SetTag("mandate.corroborated", corroborated);
        activity?.SetTag("mandate.pending_batch", due.Length > BatchSize);
        logger.LogInformation("Mandats municipaux HATVP. {Checked} vérifiés, {Corroborated} corroborés",
            Math.Min(due.Length, BatchSize), corroborated);
        return due.Length > BatchSize;
    }

    private static string WithoutDepartment(string name, string code)
    {
        var department = code.StartsWith("97", StringComparison.Ordinal) || code.StartsWith("98", StringComparison.Ordinal)
            ? code[..3] : code[..2];
        var suffix = $" ({department})";
        return name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
    }

    private static string NameKey(string? name) => string.Concat((name ?? string.Empty).Normalize(NormalizationForm.FormD)
        .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant));
}
