using Demotrack.Graph;
using Demotrack.Ingestion;

namespace Demotrack.Workers;

internal sealed record HatvpParliamentProofRun(int References, int Checked, int Parsed, int Missing, int Invalid, int Deferred);

internal sealed class HatvpParliamentProofWorker(
    GraphStore graph, HatvpParliamentReferences provider, TimeProvider clock, ILogger<HatvpParliamentProofWorker> logger)
{
    internal const int BatchLimit = 96;

    public async Task<HatvpParliamentProofRun> RunAsync(CancellationToken token, int limit = BatchLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, BatchLimit);
        using var activity = Telemetry.Activities.StartActivity("identity.hatvp_parliament.check");
        var observedAt = clock.GetUtcNow().ToString("O");
        var index = await provider.ReadListAsync(token);
        if (!await graph.StoreHatvpParliamentIndexAsync(index, observedAt, token))
        {
            return new HatvpParliamentProofRun(index.References.Count, 0, 0, 0, 0, 0);
        }

        var pending = await graph.PendingHatvpParliamentProofsAsync(index, limit, token);
        var checkedCount = 0;
        var parsed = 0;
        var missing = 0;
        var invalid = 0;
        var deferred = 0;
        foreach (var check in pending)
        {
            HatvpParliamentDeclarationProof? proof = null;
            var status = "checked";
            var delay = TimeSpan.FromDays(30);
            try
            {
                proof = await provider.ReadProofAsync(check.Reference, token);
                if (proof is null)
                {
                    status = "missing";
                    delay = TimeSpan.FromDays(7);
                    missing++;
                }
                else
                {
                    parsed++;
                }
            }
            catch (InvalidDataException)
            {
                status = "invalid";
                delay = TimeSpan.FromDays(7);
                invalid++;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException)
            {
                status = "transient";
                delay = TimeSpan.FromHours(12);
                deferred = pending.Length - checkedCount;
            }

            checkedCount++;
            if (!await graph.StoreHatvpParliamentProofAsync(index.Document.Id, check, proof, status, delay, token)
                || status == "transient")
            {
                break;
            }
        }

        activity?.SetTag("identity.references", index.References.Count);
        activity?.SetTag("identity.checked", checkedCount);
        activity?.SetTag("identity.parsed", parsed);
        activity?.SetTag("identity.deferred", deferred);
        logger.LogInformation(
            "Preuves parlementaires HATVP. {References} références, {Checked} vérifications, {Parsed} XML lus, {Missing} absents, {Invalid} invalides, {Deferred} différés",
            index.References.Count, checkedCount, parsed, missing, invalid, deferred);
        return new HatvpParliamentProofRun(index.References.Count, checkedCount, parsed, missing, invalid, deferred);
    }
}
