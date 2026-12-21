using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal static class IndependentCaptures
{
    // Finish each independent admission before requesting another part.
    // Reject invalid items locally. Transport, envelope, storage and
    // cancellation failures must still reach the caller unmodified.
    internal static async Task<IReadOnlyList<SnapshotResult>> AcceptAsync<T>(
        IAsyncEnumerable<CollectionPart<T>> parts, Func<T, Task<SnapshotResult>> accept, CancellationToken token)
    {
        var results = new List<SnapshotResult>();
        var rejected = 0;
        await foreach (var part in parts.WithCancellation(token))
        {
            rejected += part.Errors.Count;
            foreach (var item in part.Items)
            {
                token.ThrowIfCancellationRequested();
                try { results.Add(await accept(item)); }
                catch (InvalidDataException) { rejected++; }
            }
        }
        token.ThrowIfCancellationRequested();
        if (rejected != 0)
            throw new InvalidDataException($"{rejected} enregistrements n’ont pas fourni de réponse valide.");
        return results;
    }
}
