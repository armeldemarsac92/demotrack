using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Demotrack.Ingestion;

namespace Demotrack.Canonical.Ingestion;

internal static class IndependentCaptures
{
    // Each key starts a separate request. A broken response must not starve
    // later keys. A provider restriction or a caller cancellation stops the
    // stream immediately. Preserve the transport error for the scheduler.
    internal static async IAsyncEnumerable<CollectionPart<T>> ReadAsync<T>(
        IEnumerable<string> keys, Func<string, Task<T>> read, [EnumeratorCancellation] CancellationToken token)
    {
        ExceptionDispatchInfo? failure = null;
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            T item;
            try
            {
                item = await read(key);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is not PublicationRateLimitedException
                && error is HttpRequestException or IOException or InvalidDataException or TimeoutException or OperationCanceledException)
            {
                failure ??= ExceptionDispatchInfo.Capture(error);
                continue;
            }

            yield return new([item], []);
        }
        token.ThrowIfCancellationRequested();
        failure?.Throw();
    }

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
