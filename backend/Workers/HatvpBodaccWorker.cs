using Demotrack.Graph;
using Demotrack.Ingestion;

namespace Demotrack.Workers;

internal sealed class HatvpBodaccWorker(
    GraphStore graph, IHttpClientFactory clients, TimeProvider clock, ILogger<HatvpBodaccWorker> logger)
{
    internal const int BatchLimit = 12;
    private static readonly Dictionary<string, string> MandateTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["président du ca"] = "Président du conseil d’administration",
        ["président du conseil d'administration"] = "Président du conseil d’administration",
        ["président du conseil d’administration"] = "Président du conseil d’administration",
        ["présidente du ca"] = "Présidente du conseil d’administration",
        ["présidente du conseil d'administration"] = "Présidente du conseil d’administration",
        ["présidente du conseil d’administration"] = "Présidente du conseil d’administration",
        ["président du directoire"] = "Président du directoire",
        ["présidente du directoire"] = "Présidente du directoire",
        ["directeur général"] = "Directeur général",
        ["directrice générale"] = "Directrice générale",
        ["président"] = "Président",
        ["présidente"] = "Présidente"
    };

    public async Task<long> RunAsync(int limit, CancellationToken token)
    {
        using var activity = Telemetry.Activities.StartActivity("organization.hatvp_bodacc.check");
        var source = new KeyValuePair<string, object?>("source", GraphStore.HatvpBodaccSource);
        var titles = MandateTitles.Keys.ToArray();
        await graph.RestoreHatvpBodaccEvidenceAsync(token);
        var due = await graph.HatvpBodaccMandatesDueAsync(titles, limit, clock.GetUtcNow(), token);
        using var client = clients.CreateClient(GraphStore.HatvpBodaccSource);
        var checkedCount = 0;
        var corroborated = 0;
        var requests = 0;
        var claims = due.GroupBy(mandate => (mandate.GivenName, mandate.FamilyName, mandate.OrganizationName,
            Title: MandateTitles[mandate.DeclaredTitle.Trim()], mandate.From, mandate.Through, mandate.DeclaredStart, mandate.DeclaredEnd));
        foreach (var claim in claims)
        {
            if (requests++ > 0) await Task.Delay(TimeSpan.FromMilliseconds(250), clock, token);
            var started = clock.GetUtcNow();
            var (givenName, familyName, organization, title, from, through, declaredStart, declaredEnd) = claim.Key;
            BiographyOrganizationAttestation? attestation = null;
            var incompleteHistory = false;
            try
            {
                attestation = await BiographyBodaccEvidence.ObserveMandateAsync(client, clock, givenName, familyName,
                    organization, title, from, through, declaredStart, declaredEnd, token);
            }
            catch (BodaccHistoryIncompleteException)
            {
                incompleteHistory = true;
            }
            foreach (var mandate in claim)
            {
                var outcome = await graph.RecordHatvpBodaccMandateAsync(mandate, attestation, incompleteHistory,
                    started, clock.GetUtcNow(), token);
                if (outcome is null) continue;

                checkedCount++;
                if (attestation is not null) corroborated++;
                Telemetry.EmployerSearches.Add(1, source, new KeyValuePair<string, object?>("outcome", outcome));
            }
        }

        var ready = await graph.CountDueHatvpBodaccMandatesAsync(titles, clock.GetUtcNow(), token);
        Telemetry.EnrichmentBacklog.Record(ready, source);
        activity?.SetTag("mandate.lookups", requests);
        activity?.SetTag("mandate.checked", checkedCount);
        activity?.SetTag("mandate.corroborated", corroborated);
        activity?.SetTag("mandate.ready", ready);
        logger.LogInformation("Mandats HATVP et BODACC. {Checked} vérifiés, {Corroborated} corroborés, {Ready} prêts",
            checkedCount, corroborated, ready);
        return ready;
    }
}
