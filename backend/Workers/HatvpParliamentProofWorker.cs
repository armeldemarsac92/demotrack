using Demotrack.Graph;
using Demotrack.Ingestion;

namespace Demotrack.Workers;

internal sealed record HatvpParliamentProofRun(long Ready, bool Deferred);

internal sealed class HatvpParliamentProofWorker(
    GraphStore graph, HatvpParliamentReferences provider, TimeProvider clock, ILogger<HatvpParliamentProofWorker> logger)
{
    internal const int BatchLimit = 96;
    internal const int MaxBatches = 4;
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TransientProofDelay = TimeSpan.FromHours(12);

    private sealed record ProofResult(string Status, TimeSpan Delay, HatvpParliamentDeclarationProof? Proof = null);

    // The historical graph only stores downloadable rows. Preserve its
    // earlier veto before it discards rows without a document.
    internal static HatvpParliamentReference[] Uncontested(
        IReadOnlyList<HatvpParliamentReference> available, IReadOnlyList<HatvpParliamentReference> indexOnly)
    {
        static string Authority(HatvpParliamentReference entry) => entry.ActorId.Split(':', 2)[0];

        var entries = available.Concat(indexOnly).ToArray();
        var dossiers = entries.ToLookup(item => item.ActorId, item => item.DossierUrl);
        var actors = entries.ToLookup(item => (Authority(item), item.DossierUrl), item => item.ActorId);
        return available.Where(item => dossiers[item.ActorId].All(dossier => dossier == item.DossierUrl)
            && actors[(Authority(item), item.DossierUrl)].All(actor => actor == item.ActorId)).ToArray();
    }

    public async Task<HatvpParliamentProofRun> RunAsync(int batchSize, int maxBatches, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, BatchLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBatches, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBatches, MaxBatches);
        using var activity = Telemetry.Activities.StartActivity("identity.hatvp_parliament.check");
        var observedAt = clock.GetUtcNow().ToString("O");
        var directory = await provider.ReadListAsync(token);
        var index = directory with { References = Uncontested(directory.References, directory.IndexOnly) };
        if (index.References.Count == 0)
            throw new InvalidDataException("L’index HATVP ne contient aucune référence parlementaire exploitable.");
        if (!await graph.StoreHatvpParliamentIndexAsync(index, observedAt, token))
        {
            return new HatvpParliamentProofRun(0, false);
        }

        var checkedCount = 0;
        var parsed = 0;
        var missing = 0;
        var invalid = 0;
        var deferred = false;
        var batches = 0;
        while (batches < maxBatches && !deferred)
        {
            var pending = await graph.PendingHatvpParliamentProofsAsync(index, batchSize, token);
            if (pending.Length == 0) break;
            batches++;

            foreach (var check in pending)
            {
                if (checkedCount > 0) await Task.Delay(RequestInterval, clock, token);
                var result = await ReadProofAsync(check.Reference, token);
                checkedCount++;
                if (result.Proof is not null) parsed++;
                if (result.Status == "missing") missing++;
                if (result.Status == "invalid") invalid++;
                var stored = await graph.StoreHatvpParliamentProofAsync(index.Document.Id, check, result.Proof,
                    result.Status, result.Delay, token);
                deferred = !stored || result.Status == "transient";
                if (deferred) break;
            }

            if (pending.Length < batchSize) break;
        }

        var backlog = await graph.HatvpParliamentProofBacklogAsync(index.Document.Id, token);
        activity?.SetTag("identity.references", index.References.Count);
        activity?.SetTag("identity.checked", checkedCount);
        activity?.SetTag("identity.parsed", parsed);
        activity?.SetTag("identity.deferred", deferred);
        activity?.SetTag("identity.batches", batches);
        activity?.SetTag("identity.ready", backlog.Ready);
        var source = new KeyValuePair<string, object?>("source", GraphStore.HatvpParliamentProofSource);
        Telemetry.EnrichmentBacklog.Record(backlog.Ready, source);
        Telemetry.EnrichmentBacklogAge.Record(backlog.OldestSeconds, source);
        logger.LogInformation(
            "Preuves parlementaires HATVP. {References} références, {Checked} vérifications dans {Batches} lots, {Parsed} XML lus, "
            + "{Missing} absents, {Invalid} invalides, {Ready} prêts, plus ancien {OldestSeconds} s, passage différé {Deferred}",
            index.References.Count, checkedCount, batches, parsed, missing, invalid, backlog.Ready, backlog.OldestSeconds, deferred);
        return new HatvpParliamentProofRun(backlog.Ready, deferred);
    }

    private async Task<ProofResult> ReadProofAsync(HatvpParliamentReference reference, CancellationToken token)
    {
        try
        {
            var proof = await provider.ReadProofAsync(reference, token);
            return proof is null ? new("missing", TimeSpan.FromDays(7)) : new("checked", TimeSpan.FromDays(30), proof);
        }
        catch (InvalidDataException)
        {
            return new("invalid", TimeSpan.FromDays(7));
        }
        catch (Exception exception) when (exception is HttpRequestException and not HatvpRateLimitedException
            or IOException or TimeoutException)
        {
            return new("transient", TransientProofDelay);
        }
    }
}
