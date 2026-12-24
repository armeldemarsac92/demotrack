using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Core.Collect;

internal sealed record FetchResult(string Source, int New, int Unchanged, string? Error);

internal sealed class Fetcher(NpgsqlDataSource database, FileStore files, HttpClient client, TimeProvider clock)
{
    internal static HttpClient Client() => new()
    {
        Timeout = TimeSpan.FromMinutes(60),
        DefaultRequestHeaders = { { "User-Agent", "Demotrack/1.0" } }
    };

    // Une source en échec est signalée et n'arrête pas les autres.
    internal async Task<IReadOnlyList<FetchResult>> RunAsync(IEnumerable<Source> sources, bool force, CancellationToken token)
    {
        var results = new List<FetchResult>();
        foreach (var source in sources)
        {
            if (!force && !await IsDueAsync(source, token))
                continue;
            var (added, unchanged) = (0, 0);
            string? error = null;
            try
            {
                foreach (var file in await source.ListAsync(client, token))
                    if (await FetchAsync(source, file, token))
                        added++;
                    else
                        unchanged++;
            }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                error = $"{failure.GetType().Name} : {failure.Message}";
            }
            results.Add(new(source.Name, added, unchanged, error));
        }
        return results;
    }

    private async Task<bool> IsDueAsync(Source source, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var last = await db.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT max(checked_at) FROM core.document WHERE source = @Name", new { source.Name }, cancellationToken: token));
        // Une heure de marge : le calcul de la nuit ne tombe jamais exactement à la même seconde.
        return last is null || clock.GetUtcNow() - last.Value >= source.Every - TimeSpan.FromHours(1);
    }

    private async Task<bool> FetchAsync(Source source, RemoteFile file, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        if (file.Archived && await db.ExecuteAsync(new CommandDefinition("""
            UPDATE core.document SET checked_at = @now WHERE source = @Name AND external_id = @ExternalId
            """, new { source.Name, file.ExternalId, now = clock.GetUtcNow() }, cancellationToken: token)) > 0)
            return false;

        using var response = await client.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(token);
        var (sha256, bytes) = await files.SaveAsync(source.Name, content, token);
        if (bytes == 0 || response.Content.Headers.ContentLength is { } announced && announced != bytes)
            throw new InvalidDataException($"{file.ExternalId} : fichier vide ou incomplet.");

        var publishedOn = file.PublishedOn;
        if (publishedOn is null)
        {
            await using var saved = files.Read(source.Name, sha256);
            publishedOn = source.PublishedOn(saved);
        }
        return await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            INSERT INTO core.document (id, source, external_id, sha256, url, license, published_on, byte_count, fetched_at, checked_at)
            VALUES (@id, @Name, @ExternalId, @sha256, @Url, @License, @published, @bytes, @now, @now)
            ON CONFLICT (source, external_id, sha256) DO UPDATE SET checked_at = excluded.checked_at
            RETURNING xmax = 0
            """, new
        {
            id = Ids.From(source.Name, file.ExternalId, sha256), source.Name, file.ExternalId, sha256, file.Url, source.License,
            published = publishedOn?.ToDateTime(TimeOnly.MinValue), bytes, now = clock.GetUtcNow()
        }, cancellationToken: token));
    }
}

internal static class Ids
{
    // Un identifiant tiré du contenu : la même entrée redonne toujours le même.
    internal static Guid From(params ReadOnlySpan<string?> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            // La longueur sépare les parties : ("ab", "c") et ("a", "bc") diffèrent, une valeur absente aussi.
            hash.AppendData(BitConverter.GetBytes(part?.Length ?? -1));
            hash.AppendData(Encoding.UTF8.GetBytes(part ?? ""));
        }
        return new Guid(hash.GetHashAndReset().AsSpan(0, 16), bigEndian: true);
    }
}
