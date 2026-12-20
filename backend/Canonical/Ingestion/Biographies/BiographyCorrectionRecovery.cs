using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyPublicationRepository;

namespace Demotrack.Canonical;

// An interrupted edition could be lost by the former collection cursor.
// Reopen a dependent machine decision only while both readings are authorized.
// The published collection is rebuilt from the original observations.
internal static class BiographyCorrectionRecovery
{
    internal static async Task<SnapshotResult?> ResumeAsync(NpgsqlConnection db, IConfiguration configuration,
        BiographyPublicationMapping publication, BiographyReadingQueue.Member[] work, DateOnly today, CancellationToken token)
    {
        var documents = work.GroupBy(m => m.BiographyId)
            .Where(g => g.Select(m => m.Fingerprint).Distinct().Skip(1).Any())
            .SelectMany(g => g.Select(m => m.Id)).ToArray();
        if (documents.Length == 0)
            return null;

        var source = publication.Source;
        await using var tx = await db.BeginTransactionAsync(token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var decisions = await AppliedCorrectionsAsync(db, tx, documents, token);
        if (decisions.Length == 0)
            return null;
        var outstanding = await BiographyReadingQueue.ReadAsync(db, tx, configuration, publication, token);
        if (!work.SequenceEqual(outstanding))
            return new(null, revision, "superseded", 0);

        var (latest, _) = await ReadLatestBatchAsync(db, tx, source, token);
        var history = await PreviousFactsAsync(db, tx, source, latest, decisions.Select(d => d.PersonKey).Distinct().ToArray(), token);
        var current = history.Where(p => p.BatchId == latest && p.WasPublic).Select(p => p.OriginId).ToHashSet();
        var original = history.Where(p => p.WasPublic && p.PriorObservationId is not null).ToDictionary(p => p.PriorObservationId!.Value);
        var affected = decisions.Where(d => current.Contains(d.ReplacementId) && original.ContainsKey(d.PriorId)).ToArray();
        if (affected.Length == 0)
            return null;

        var suspended = affected.Select(d => d.ReplacementId).ToArray();
        await PositionRelationRepository.SetSuspendedAsync(db, tx, suspended, true, token);
        var repository = new PositionHistoryRepository(db, tx, token);
        var configurationFingerprint = BiographyCapture.CorrectionFingerprint(configuration, source);
        foreach (var decision in affected)
            await repository.RecordReviewAsync(decision.DocumentId, JsonSerializer.Deserialize<PositionCorrection>(decision.Correction)!,
                configurationFingerprint, decision.PriorId, "coverage-pending", decision.RelationId);

        var restored = affected.Select(d => original[d.PriorId]).DistinctBy(p => p.RoleKey).ToList();
        var digest = BiographyValues.Digest(new { Source = source, Pending = work.Select(m => m.Fingerprint).Distinct().Order(StringComparer.Ordinal) });
        var result = await BiographyPublication.PublishAsync(db, tx, publication, digest, current.Count, restored, [],
            new DateTimeOffset(work.Max(m => m.CapturedAt), TimeSpan.Zero), today, token, suspended: suspended);
        if (result.Outcome == "accepted")
            await tx.CommitAsync(token);
        return result;
    }
}
