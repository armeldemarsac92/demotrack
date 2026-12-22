using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record OrganizationFiling(ObservationDocument Document, OrganizationObservation Observation, long Revision)
{
    internal bool Revoked { get; init; }
}

// A selection only controls acquisition. Each filing has its own native revision,
// original document, admission and outbox event. An omission has no semantics.
internal static class HistoricalFilings
{
    internal const string Scope = "filing:";

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, string source,
        IReadOnlyList<OrganizationFiling> readings, CancellationToken token)
    {
        if (readings.Count == 0 || readings.DistinctBy(r => (r.Document.ExternalId, r.Revision)).Count() != readings.Count ||
            readings.Any(r => r.Revision < 0 || string.IsNullOrWhiteSpace(r.Document.ExternalId) ||
                !r.Observation.Evidence.IsPublic || r.Observation.Evidence.Capture is not null))
            throw new InvalidDataException("Un dépôt public ne peut présenter deux éditions de même rang.");

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var repository = new FilingRepository(db, tx, token);
        var latest = readings.GroupBy(r => r.Document.ExternalId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(r => r.Revision), StringComparer.Ordinal);
        var history = await repository.CurrentAsync(source, latest.Keys.ToArray());
        var changed = new HashSet<Guid>();
        var observations = 0;
        var result = new SnapshotResult(null, revision, "unchanged", 0);
        foreach (var item in readings.OrderBy(r => r.Document.ExternalId, StringComparer.Ordinal).ThenBy(r => r.Revision))
        {
            var document = item.Document;
            var prior = history.GetValueOrDefault(document.ExternalId);
            if (prior is not null && item.Revision <= prior.NativeRevision)
            {
                if (item.Revision < prior.NativeRevision)
                {
                    if (result.Outcome == "unchanged" && latest[document.ExternalId] < prior.NativeRevision)
                        result = new(null, revision, "preserved-current-edition", 0);
                    continue;
                }

                if (prior.Sha256 is not null && document.Sha256 != prior.Sha256)
                    throw new InvalidDataException("Deux lectures du même rectificatif portent des contenus différents.");

                await repository.ConfirmAsync(source, document.ExternalId, document.CollectedAt);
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

            // Even a withheld correction supersedes the earlier assertion. Only
            // the record key and its revision survive when no receipt is allowed.
            await repository.RecordAsync(source, item, accepted.BatchId);
            if (prior?.BatchId is { } replaced)
                changed.Add(replaced);
            history[document.ExternalId] = new(document.ExternalId, item.Revision,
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
        await tx.CommitAsync(token);
        return result with { Observations = observations };
    }
}
