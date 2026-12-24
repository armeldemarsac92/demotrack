using System.Text.Json;
using Dapper;
using Demotrack.Core.Collect;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Core.Reading;

internal sealed record ReadResult(string Source, int Documents, IReadOnlyDictionary<string, int> Counts, string? Error);

// Lit les fichiers non encore lus et garde l'historique : une ligne absente d'une nouvelle édition reste,
// avec la dernière date où elle a été vue. Le résultat ne dépend pas de l'ordre de lecture des fichiers.
internal sealed class Reader(NpgsqlDataSource database, FileStore files)
{
    private static readonly Table[] Tables =
    [
        new("person_mention", typeof(PersonMention),
            ["raw_name", "given_names", "family_name", "usage_name", "civility", "birth_raw", "identifiers", "attributes"]),
        new("org_mention", typeof(OrgMention), ["label", "kind", "identifiers", "attributes"]),
        new("claim", typeof(Claim),
            ["kind", "person_id", "org_id", "other_person_id", "other_org_id", "title", "starts_raw", "starts_on", "starts_precision",
                "ends_raw", "ends_on", "ends_precision", "attributes"]),
        new("activity", typeof(Activity),
            ["kind", "title", "starts_raw", "starts_on", "starts_precision", "ends_raw", "ends_on", "ends_precision", "status",
                "amount", "parent_id", "details"]),
        new("participation", typeof(Participation), ["activity_id", "person_id", "org_id", "role", "value"])
    ];

    private sealed record Table(string Name, Type Row, string[] Columns);

    internal async Task<IReadOnlyList<ReadResult>> RunAsync(IEnumerable<Source> sources, CancellationToken token)
    {
        var results = new List<ReadResult>();
        foreach (var source in sources)
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            var documents = 0;
            string? error = null;
            try
            {
                await ForgetOldVersionsAsync(source, token);
                foreach (var (id, sha256, edition) in await PendingAsync(source, token))
                {
                    foreach (var (kind, count) in await ReadAsync(source, id, sha256, edition, token))
                        counts[kind] = counts.GetValueOrDefault(kind) + count;
                    documents++;
                }
            }
            catch (Exception failure) when (!token.IsCancellationRequested)
            {
                error = $"{failure.GetType().Name} : {failure.Message}";
            }
            if (documents > 0 || error is not null)
                results.Add(new(source.Name, documents, counts, error));
        }
        return results;
    }

    private async Task ForgetOldVersionsAsync(Source source, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        if (await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM core.document WHERE source = @Name AND reader_version <> @ReaderVersion)
            """, new { source.Name, source.ReaderVersion }, transaction, cancellationToken: token)))
        {
            foreach (var table in Tables.Reverse())
                await db.ExecuteAsync(new CommandDefinition($"DELETE FROM core.{table.Name} WHERE source = @Name",
                    new { source.Name }, transaction, commandTimeout: 0, cancellationToken: token));
            await db.ExecuteAsync(new CommandDefinition(
                "UPDATE core.document SET reader_version = NULL, reading = NULL WHERE source = @Name",
                new { source.Name }, transaction, cancellationToken: token));
        }
        await transaction.CommitAsync(token);
    }

    private async Task<List<(Guid Id, string Sha256, Edition Edition)>> PendingAsync(Source source, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        return [.. (await db.QueryAsync<(Guid, string, string, string, DateOnly)>(new CommandDefinition("""
            SELECT id, sha256, external_id, url, coalesce(published_on, (fetched_at AT TIME ZONE 'UTC')::date)
            FROM core.document WHERE source = @Name AND reader_version IS NULL ORDER BY 5, external_id, sha256
            """, new { source.Name }, cancellationToken: token)))
            .Select(row => (row.Item1, row.Item2, new Edition(row.Item3, row.Item4, row.Item5)))];
    }

    private async Task<SortedDictionary<string, int>> ReadAsync(Source source, Guid document, string sha256, Edition edition, CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        foreach (var table in Tables)
            await db.ExecuteAsync(new CommandDefinition(
                $"CREATE TEMP TABLE {table.Name} ON COMMIT DROP AS SELECT * FROM core.{table.Name} WITH NO DATA",
                transaction: transaction, cancellationToken: token));

        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        await using (var content = files.Read(source.Name, sha256))
            foreach (var batch in source.Read(content, edition).Chunk(20_000))
            {
                foreach (var rejection in batch.OfType<Rejection>())
                    Count("rejet : " + rejection.Reason, 1);
                foreach (var table in Tables)
                {
                    var rows = batch.Where(row => row.GetType() == table.Row).DistinctBy(row => row.Id(source.Name)).ToArray();
                    if (rows.Length == 0)
                        continue;
                    Count(table.Name, rows.Length);
                    await CopyAsync(db, table, rows, source.Name, document, edition.Date, token);
                }
            }

        foreach (var table in Tables)
        {
            var columns = $"id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen, {string.Join(", ", table.Columns)}";
            // La preuve gardée est celle de l'édition la plus récente. À date égale, la plus petite l'emporte.
            await db.ExecuteAsync(new CommandDefinition($"""
                INSERT INTO core.{table.Name} AS kept ({columns})
                SELECT DISTINCT ON (id) {columns} FROM pg_temp.{table.Name} ORDER BY id, locator COLLATE "C"
                ON CONFLICT (id) DO UPDATE SET
                    first_seen = least(kept.first_seen, excluded.first_seen),
                    last_seen = greatest(kept.last_seen, excluded.last_seen),
                    (document_id, locator, excerpt) = (SELECT v.document_id, v.locator, v.excerpt FROM (VALUES
                        (kept.last_seen, kept.document_id, kept.locator, kept.excerpt),
                        (excluded.last_seen, excluded.document_id, excluded.locator, excluded.excerpt)) AS v (seen, document_id, locator, excerpt)
                        ORDER BY v.seen DESC, v.document_id LIMIT 1)
                """, transaction: transaction, commandTimeout: 0, cancellationToken: token));
        }
        await db.ExecuteAsync(new CommandDefinition(
            "UPDATE core.document SET reader_version = @ReaderVersion, reading = @reading::jsonb WHERE id = @document",
            new { source.ReaderVersion, reading = JsonSerializer.Serialize(counts, Row.Json), document }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return counts;

        void Count(string kind, int count) => counts[kind] = counts.GetValueOrDefault(kind) + count;
    }

    private static async Task CopyAsync(NpgsqlConnection db, Table table, Row[] rows, string source, Guid document, DateOnly seen,
        CancellationToken token)
    {
        await using var writer = await db.BeginBinaryImportAsync($"""
            COPY pg_temp.{table.Name} (id, source, record_key, content_hash, document_id, locator, excerpt, first_seen, last_seen,
            {string.Join(", ", table.Columns)}) FROM STDIN (FORMAT binary)
            """, token);
        foreach (var row in rows)
        {
            await writer.StartRowAsync(token);
            object?[] shared = [row.Id(source), source, row.Key, row.Hash(source), document, row.Locator, row.Excerpt, seen, seen];
            foreach (var value in shared.Concat(Values(row, source)))
                await (value switch
                {
                    null => writer.WriteNullAsync(token),
                    JsonText json => writer.WriteAsync(json.Value, NpgsqlDbType.Jsonb, token),
                    string text => writer.WriteAsync(text.Replace("\0", ""), NpgsqlDbType.Text, token),
                    Guid id => writer.WriteAsync(id, NpgsqlDbType.Uuid, token),
                    DateOnly date => writer.WriteAsync(date, NpgsqlDbType.Date, token),
                    decimal amount => writer.WriteAsync(amount, NpgsqlDbType.Numeric, token),
                    _ => throw new InvalidOperationException($"Type inattendu : {value.GetType()}.")
                });
        }
        await writer.CompleteAsync(token);
    }

    private sealed record JsonText(string Value);

    // Même ordre que les colonnes de Tables.
    private static object?[] Values(Row row, string source) => row switch
    {
        PersonMention p => [p.RawName, p.GivenNames, p.FamilyName, p.UsageName, p.Civility, p.Birth, new JsonText(p.IdentifiersJson), new JsonText(p.AttributesJson)],
        OrgMention o => [o.Label, o.Kind, new JsonText(o.IdentifiersJson), new JsonText(o.AttributesJson)],
        Claim c => [c.Kind, c.Person?.Id(source), c.Org?.Id(source), c.OtherPerson?.Id(source), c.OtherOrg?.Id(source), c.Title,
            c.Starts?.Raw, c.Starts?.Value, c.Starts?.Precision, c.Ends?.Raw, c.Ends?.Value, c.Ends?.Precision, new JsonText(c.AttributesJson)],
        Activity a => [a.Kind, a.Title, a.Starts?.Raw, a.Starts?.Value, a.Starts?.Precision, a.Ends?.Raw, a.Ends?.Value, a.Ends?.Precision,
            a.Status, a.Amount, a.Parent?.Id(source), new JsonText(a.DetailsJson)],
        Participation p => [p.Activity.Id(source), p.Person?.Id(source), p.Org?.Id(source), p.Role, p.Value],
        _ => throw new InvalidOperationException()
    };
}
