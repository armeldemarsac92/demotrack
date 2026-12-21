using System.Globalization;
using System.Net;
using static Demotrack.Canonical.Ingestion.DocumentaryReviewRepository;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class DocumentaryReviewImport(NpgsqlDataSource dataSource, CadaConnector cada, WikidataConnector wikidata,
    TimeProvider clock)
{
    internal static readonly JournalSource CadaJournal = new(CadaConnector.Source, "b.publication_mode = 'private_facts'");
    internal static readonly JournalSource WikidataJournal = new(WikidataConnector.Source, "b.publication_mode = 'private_facts'");

    public async Task<SnapshotResult> ImportCadaAsync(string manifestPath, string documentPath, CancellationToken token)
    {
        var submission = await cada.ReadAsync(manifestPath, documentPath, token);
        var snapshot = CanonicalCadaObservations.Build(submission);
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        var revision = await SnapshotStore.LockSourceAsync(db, transaction, snapshot.Source, token);
        if (await DocumentWithdrawnAsync(db, transaction, snapshot, token))
            return new(null, revision, "withdrawn", 0);
        var previous = await ReadCurrentAsync(db, transaction, snapshot.Source, submission.CollectionId, token);

        if (PreviousCaptureIsLater(previous, snapshot.Document))
            return new(null, revision, "superseded", 0);
        var date = submission.UpdatedAt ?? submission.Document.PublishedAt;
        if (date is not null)
        {
            var previousDate = await LatestDocumentDateAsync(db, transaction, snapshot.Source, submission.CollectionId, token);
            if (previousDate is not null && LatestPossibleDate(date) < EarliestPossibleDate(previousDate))
                throw new InvalidDataException("La pièce CADA atteste une date antérieure à la version déjà validée.");
        }
        if (SameEdition(previous, snapshot.Document))
            return await ConfirmAsync(db, transaction, previous!, snapshot.Document, token);
        return await AcceptAsync(db, transaction, snapshot, submission.CollectionId, previous, null, null, token);
    }

    public async Task<IReadOnlyList<SnapshotResult>> ImportWikidataAsync(CancellationToken token)
    {
        var (results, _) = await ReadWikidataAsync(null, TimeSpan.Zero, token);
        if (results.Count == 0)
            throw new InvalidOperationException("Aucune notice biographique officielle active pour la sélection Wikidata.");
        return results;
    }

    public async Task<(TimeSpan Delay, string? Outcome)> CollectWikidataAsync(DateTimeOffset now, TimeSpan interval, CancellationToken token)
    {
        var (results, delay) = await ReadWikidataAsync(now, interval, token);
        return (delay, Summarize(results)?.Outcome);
    }

    private async Task<(IReadOnlyList<SnapshotResult> Results, TimeSpan Delay)> ReadWikidataAsync(
        DateTimeOffset? now, TimeSpan interval, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var collection = new ProviderCollection(db, WikidataConnector.Source);
        if (!await collection.TryLockAsync(token))
            throw new InvalidOperationException("Une collecte Wikidata est déjà en cours.");
        if (await collection.PendingAsync(clock.GetUtcNow(), token) is { } blocked)
            throw new PublicationRateLimitedException(blocked.Until, (HttpStatusCode?)blocked.Status ?? HttpStatusCode.TooManyRequests);

        var (eligible, delay) = await SelectWikidataAsync(db, now, interval, token);
        if (eligible.Count == 0)
            return ([], delay);

        var notices = eligible.ToDictionary(i => i.Qid, CanonicalWikidataObservations.PrimaryNotice);
        try
        {
            var results = await IndependentCaptures.AcceptAsync(
                wikidata.ReadBatchesAsync(eligible, token),
                item => AcceptWikidataAsync(db, item, notices[item.Qid], token), token);
            return (results, delay);
        }
        catch (PublicationRateLimitedException error)
        {
            await collection.DeferAsync(error.BlockedUntil, error.StatusCode);
            throw;
        }
    }

    // A due edition is selected by entity. Successful captures persist their next
    // collection deadline even if another entity fails or the worker restarts.
    private async Task<(IReadOnlyList<WikidataSelection> Eligible, TimeSpan Delay)> SelectWikidataAsync(
        NpgsqlConnection db, DateTimeOffset? now, TimeSpan interval, CancellationToken token)
    {
        var selections = wikidata.Selections();
        if (selections.Count == 0)
            throw new InvalidOperationException("Une sélection Wikidata autorisée doit être configurée.");

        var eligible = new List<WikidataSelection>();
        var delay = interval;
        foreach (var selection in selections)
        {
            var notice = CanonicalWikidataObservations.PrimaryNotice(selection);
            if (!await IsVisibleAsync(db, null, notice, token) ||
                await ScopeWithdrawnAsync(db, null, WikidataConnector.Source, selection.Qid, token))
                continue;

            if (now is { } checkedAt && await ReadCurrentAsync(db, null, WikidataConnector.Source, selection.Qid, token) is { } current)
            {
                var untilDue = current.CollectedAt + interval - checkedAt.UtcDateTime;
                if (untilDue > TimeSpan.Zero)
                {
                    delay = untilDue < delay ? untilDue : delay;
                    continue;
                }
            }
            eligible.Add(selection);
        }
        return (eligible, delay);
    }

    internal static SnapshotResult? Summarize(IReadOnlyList<SnapshotResult> results)
    {
        if (results.Count == 0)
            return null;
        var outcome = results.FirstOrDefault(result => result.Outcome is not ("accepted" or "unchanged" or "withdrawn" or "superseded"))?.Outcome
            ?? (results.Any(result => result.Outcome == "accepted") ? "accepted" :
                results.Any(result => result.Outcome == "unchanged") ? "unchanged" : results[0].Outcome);
        return new(null, results.Max(result => result.Revision), outcome, results.Sum(result => result.Observations));
    }

    private static async Task<SnapshotResult> AcceptWikidataAsync(NpgsqlConnection db, WikidataSnapshot input,
        OfficialNotice notice, CancellationToken token)
    {
        var snapshot = CanonicalWikidataObservations.Build(input);
        await using var transaction = await db.BeginTransactionAsync(token);
        // Serialize the admission with corrections and withdrawals of the official notice.
        await SnapshotStore.LockSourceAsync(db, transaction, notice.Source, token);
        var revision = await SnapshotStore.LockSourceAsync(db, transaction, snapshot.Source, token);
        if (!await IsVisibleAsync(db, transaction, notice, token))
            return new(null, revision, "superseded", 0);
        if (await ScopeWithdrawnAsync(db, transaction, snapshot.Source, input.Qid, token) ||
            await DocumentWithdrawnAsync(db, transaction, snapshot, token))
            return new(null, revision, "withdrawn", 0);

        var previous = await ReadCurrentAsync(db, transaction, snapshot.Source, input.Qid, token);
        // A missing entity has no provider revision. Its collection time
        // orders it against a delayed answer from either direction.
        if ((input.Revision == 0 || previous?.ProviderRevision is null) && PreviousCaptureIsLater(previous, snapshot.Document))
            return new(null, revision, "superseded", 0);
        var edition = await LatestEditionAsync(db, transaction, snapshot.Source, input.Qid, token);
        if (input.Revision > 0 && edition is not null)
        {
            if (input.Revision < edition.Revision)
                return new(null, revision, "superseded", 0);
            if (input.Revision == edition.Revision)
            {
                var conflicting = !edition.Withdrawn && snapshot.Document.Sha256 != edition.Sha256;
                if (conflicting)
                {
                    await DisputeAsync(db, transaction, snapshot.Source, input.Qid, edition, snapshot.Document, token);
                    await transaction.CommitAsync(token);
                }
                if (conflicting || edition.Disputed)
                    throw new InvalidDataException("Une révision Wikidata contient deux contenus distincts.");
                if (!edition.Withdrawn && PreviousCaptureIsLater(previous, snapshot.Document))
                    return new(null, revision, "superseded", 0);
            }
        }
        if (SameEdition(previous, snapshot.Document) && await MatchesAsync(db, transaction, previous!.BatchId, notice, token))
            return await ConfirmAsync(db, transaction, previous!, snapshot.Document, token);
        return await AcceptAsync(db, transaction, snapshot, input.Qid, previous, notice, input.Revision == 0 ? null : input.Revision, token);
    }

    private static async Task<SnapshotResult> AcceptAsync(NpgsqlConnection db, NpgsqlTransaction transaction,
        ObservationSnapshot snapshot, string scope, CurrentCapture? previous, OfficialNotice? notice, long? providerRevision, CancellationToken token)
    {
        var result = await SnapshotStore.AcceptAsync(db, transaction, snapshot, scope, previous?.Revision, token,
            privateAdmission: PrivateAdmission.Review);
        if (result.Outcome != "accepted")
            return result;
        if (notice is not null)
            await BindNoticeAsync(db, transaction, result.BatchId!.Value, notice, providerRevision, token);
        await transaction.CommitAsync(token);
        return result;
    }

    private static bool SameEdition(CurrentCapture? previous, ObservationDocument incoming) => previous is not null &&
        (previous.ExternalId, previous.Version, previous.Sha256) == (incoming.ExternalId, incoming.Version, incoming.Sha256);

    private static bool PreviousCaptureIsLater(CurrentCapture? previous, ObservationDocument incoming) =>
        previous is not null && incoming.CollectedAt.UtcDateTime < previous.CollectedAt;

    private static DateOnly EarliestPossibleDate(string value) => DateOnly.ParseExact(value.Length switch
    {
        4 => value + "-01-01",
        7 => value + "-01",
        _ => value
    }, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly LatestPossibleDate(string value)
    {
        var date = EarliestPossibleDate(value);
        return value.Length switch
        {
            4 => new DateOnly(date.Year, 12, 31),
            7 => new DateOnly(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month)),
            _ => date
        };
    }
}
