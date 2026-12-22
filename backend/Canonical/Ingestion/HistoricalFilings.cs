using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OrganizationFiling(ObservationDocument Document, OrganizationObservation Observation, long Revision)
{
    internal string? UniqueNotice { get; init; }
    internal bool Revoked { get; init; }
    internal FilingClosure? Closure { get; init; }
    internal string? DepositType { get; init; }
}

// A selection only controls acquisition. Each filing has its own native revision,
// original document, admission and outbox event. An omission has no semantics.
internal static class HistoricalFilings
{
    internal const string Scope = "filing:";

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, string source,
        IReadOnlyList<OrganizationFiling> readings, CancellationToken token)
    {
        var groups = readings.ToLookup(item => item.Document.ExternalId, StringComparer.Ordinal);
        await using var db = await dataSource.OpenConnectionAsync(token);
        return await CollectAsync(db, source, groups.Select(group => group.Key),
            key => Task.FromResult<IReadOnlyList<OrganizationFiling>>(groups[key].ToArray()), token);
    }

    internal static async Task<SnapshotResult> CollectAsync(NpgsqlConnection db, string source,
        IEnumerable<string> keys, Func<string, Task<IReadOnlyList<OrganizationFiling>>> read, CancellationToken token)
    {
        async Task<IReadOnlyList<OrganizationFiling>> Chain(string key)
        {
            var chain = await read(key);
            if (string.IsNullOrWhiteSpace(key) || chain.Count == 0 || chain.DistinctBy(item => item.Revision).Count() != chain.Count ||
                chain.Any(item => item.Document.ExternalId != key || item.Revision < 0 ||
                    !item.Observation.Evidence.IsPublic || item.Observation.Evidence.Capture is not null))
                throw new InvalidDataException("La chaîne des éditions du dépôt est invalide.");
            return chain;
        }

        var results = await IndependentCaptures.AcceptAsync(IndependentCaptures.ReadAsync(keys, Chain, token),
            chain => AcceptChainAsync(db, source, chain, token), token);
        if (results.Count == 0)
            throw new InvalidDataException("Aucune référence de dépôt à traiter.");

        var current = results.LastOrDefault(r => r.Outcome == "accepted")
            ?? results.LastOrDefault(r => r.Outcome == "withdrawn")
            ?? results.LastOrDefault(r => r.Outcome == "preserved-current-edition")
            ?? results[^1];
        return current with { Observations = results.Sum(r => r.Observations) };
    }

    private static async Task<SnapshotResult> AcceptChainAsync(NpgsqlConnection db, string source,
        IReadOnlyList<OrganizationFiling> chain, CancellationToken token)
    {
        var key = chain[0].Document.ExternalId;
        await using var tx = await db.BeginTransactionAsync(token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var repository = new FilingRepository(db, tx, token);
        var prior = await repository.CurrentAsync(source, key);
        var latest = chain.Max(r => r.Revision);
        var changed = new HashSet<Guid>();
        var observations = 0;
        var result = new SnapshotResult(null, revision, "unchanged", 0);
        foreach (var item in chain.OrderBy(r => r.Revision))
        {
            var document = item.Document;
            if (item.UniqueNotice is { } notice)
                await repository.EnsureUniqueNoticeAsync(source, key, notice);
            if (prior is not null && item.Revision <= prior.NativeRevision)
            {
                if (item.Revision < prior.NativeRevision)
                {
                    await repository.RecoverClosureAsync(source, item);
                    if (result.Outcome == "unchanged" && latest < prior.NativeRevision)
                        result = new(null, revision, "preserved-current-edition", 0);
                    continue;
                }

                if (prior.Sha256 is not null && document.Sha256 != prior.Sha256)
                    throw new InvalidDataException("Deux lectures du même rectificatif portent des contenus différents.");

                await repository.ConfirmAsync(source, item);
                if (prior.BatchId is null && result.Outcome != "accepted")
                    result = new(null, revision, "withdrawn", 0);
                continue;
            }

            var snapshot = new ObservationSnapshot(source, document, item.Revoked ? [] : [item.Observation],
                1, 0, new Dictionary<string, int>());
            var accepted = await SnapshotStore.AcceptAsync(db, tx, snapshot, Scope + "record:" + document.ExternalId, prior?.Revision,
                token, filing: item);
            if (accepted is not ({ Outcome: "accepted", BatchId: not null } or { Outcome: "withdrawn", BatchId: null }))
                throw new InvalidDataException("Le dépôt ne correspond pas à la portée de son édition.");

            // A withheld correction supersedes the assertion. Its tombstone
            // guards the record and notice keys without retaining the document.
            await repository.RecordAsync(source, item, accepted.BatchId);
            if (prior?.BatchId is { } replaced)
                changed.Add(replaced);
            prior = new(document.ExternalId, item.Revision,
                accepted.BatchId is null ? null : document.Sha256, accepted.BatchId, accepted.Revision);
            if (accepted.BatchId is null)
            {
                if (result.Outcome != "accepted")
                    result = accepted;
                continue;
            }

            observations += accepted.Observations;
            result = accepted;
        }

        // A corrected proof is no longer current, even before delivery of the
        // new event. Keep another published exercise available in the meantime.
        if (changed.Count > 0)
        {
            var affected = changed.ToArray();
            await new FilingIdentityProjection(db, tx, token).RefreshAsync(affected);
            await new RegisterIdentities(db, tx, token).RefreshAsync(new ProjectionChange(affected), "observation_batch");
        }
        await repository.CompleteAsync(source, key);
        await tx.CommitAsync(token);
        return result with { Observations = observations };
    }
}
