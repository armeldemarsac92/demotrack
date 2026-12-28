using System.Net;
using Dapper;
using Npgsql;

namespace Demotrack.Core.Collect;

internal sealed record FetchResult(string Source, int New, int Unchanged, string? Error);

internal sealed class Fetcher(NpgsqlDataSource database, FileStore files, HttpClient client, TimeProvider clock)
{
    // Demotrack__Sample désigne le dossier du jeu d'exemple. Sans lui, les vraies sources sont lues.
    internal static HttpClient Client(IConfiguration configuration) => new(configuration["Demotrack:Sample"] is { Length: > 0 } sample ? new Sample(sample) : Steady.Handler(TimeSpan.FromMinutes(2)))
    {
        Timeout = TimeSpan.FromMinutes(60),
        DefaultRequestHeaders = { { "User-Agent", "open-data-client/1.0" } }
    };

    // Une source en échec est signalée et n'arrête pas les autres.
    internal async Task<IReadOnlyList<FetchResult>> RunAsync(IEnumerable<Source> sources, bool force, CancellationToken token)
    {
        var results = new List<FetchResult>();
        foreach (var source in sources)
        {
            if (!force && !await IsDueAsync(source, token))
                continue;
            var (added, unchanged, missing) = (0, 0, 0);
            string? error = null;
            try
            {
                foreach (var file in source is LookupSource lookup ? await UnknownAsync(lookup, token) : await source.ListAsync(client, token))
                    try
                    {
                        if (await FetchAsync(source, file, token))
                            added++;
                        else
                            unchanged++;
                    }
                    // Un fichier annoncé par la source mais absent n'arrête pas les suivants.
                    catch (HttpRequestException failure) when (failure.StatusCode == HttpStatusCode.NotFound)
                    {
                        missing++;
                    }
                if (missing > 0)
                    error = $"{missing} fichier(s) annoncé(s) par la source mais introuvable(s)";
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

    // Les questions jamais posées, ou posées il y a trop longtemps. Une collecte interrompue reprend où elle s'est arrêtée.
    private async Task<IReadOnlyList<RemoteFile>> UnknownAsync(LookupSource source, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        var asked = await db.QueryAsync<string>(new CommandDefinition(source.Asking, commandTimeout: 0, cancellationToken: token));
        var known = (await db.QueryAsync<string>(new CommandDefinition("SELECT external_id FROM core.document WHERE source = @Name AND checked_at > @since",
            new { source.Name, since = source.Renew is { } renew ? clock.GetUtcNow() - renew : DateTimeOffset.MinValue }, cancellationToken: token))).ToHashSet();
        return [.. source.Lookups(asked).Where(f => !known.Contains(f.ExternalId))];
    }

    // Le temps laissé au producteur pour commencer à répondre. Le téléchargement qui suit peut durer, tant qu'il avance (Steady).
    internal TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(2);

    // Une question restée sans réponse est reposée. Un producteur saturé dit quand revenir. Au-delà d'une minute, la collecte reprendra la nuit suivante.
    private async Task<HttpResponseMessage> GetAsync(Source source, string url, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            await Task.Delay(source.Pause, clock, token);
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(token);
            patience.CancelAfter(Patience);
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, patience.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                if (attempt == 5)
                    throw new TimeoutException($"{url} : aucune réponse après {attempt} essais.");
                continue;
            }
            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                || attempt == 5 || wait > TimeSpan.FromMinutes(1))
                return response;
            response.Dispose();
            await Task.Delay(wait, clock, token);
        }
    }

    // L'empreinte, la taille, et la taille annoncée quand le producteur la donne.
    private async Task<(string Sha256, long Bytes, long? Announced)> SaveAsync(Source source, RemoteFile file, CancellationToken token)
    {
        if (source.OpenAsync(client, file, token) is { } opening)
        {
            await Task.Delay(source.Pause, clock, token);
            await using var part = await opening;
            var (hash, size) = await files.SaveAsync(source.Name, part, token);
            return (hash, size, null);
        }
        using var response = await GetAsync(source, file.Url, token);
        response.EnsureSuccessStatusCode();
        await using var content = new Resumed(client, file.Url, response, TimeSpan.FromSeconds(2));
        var (sha256, bytes) = await files.SaveAsync(source.Name, content, token);
        return (sha256, bytes, response.Content.Headers.ContentLength);
    }

    private async Task<bool> FetchAsync(Source source, RemoteFile file, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        if (file.Archived && await db.ExecuteAsync(new CommandDefinition("""
            UPDATE core.document SET checked_at = @now WHERE source = @Name AND external_id = @ExternalId AND url = @Url
            """, new { source.Name, file.ExternalId, file.Url, now = clock.GetUtcNow() }, cancellationToken: token)) > 0)
            return false;

        var (sha256, bytes, announced) = await SaveAsync(source, file, token);
        if (bytes == 0 || announced is not null && announced != bytes)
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
