using System.Text.Json;
using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Collect;
using Demotrack.Core.Llm;
using Npgsql;

namespace Demotrack.Core.Reading;

internal sealed record ReadResult(string Source, int Documents, IReadOnlyDictionary<string, int> Counts, string? Error);

// Lit les fichiers non encore lus et garde l'historique : une ligne absente d'une nouvelle édition reste,
// avec la dernière date où elle a été vue. Le résultat ne dépend pas de l'ordre de lecture des fichiers.
internal sealed class Reader(NpgsqlDataSource database, FileStore files)
{
    // Relire les fichiers qui attendent des réponses du LLM.
    internal bool Again { get; init; }

    // Les questions encore jamais posées, les textes les plus récents d'abord. Plus qu'on ne peut en payer en un jour.
    internal IReadOnlyList<Question> Missing => [.. missing.UnorderedItems.OrderByDescending(q => q.Priority).Select(q => q.Element)];
    private readonly PriorityQueue<Question, int> missing = new();
    private const int MostMissing = 20_000;
    private const string Known = "corrections connues";

    private static readonly string[] SharedColumns =
        ["id", "source", "record_key", "content_hash", "document_id", "locator", "excerpt", "first_seen", "last_seen"];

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
        var kept = source.Keeping is { } asked ? (await db.QueryAsync<string>(new CommandDefinition(asked, commandTimeout: 0, cancellationToken: token))).ToHashSet() : [];
        return [.. (await db.QueryAsync<(Guid, string, string, string, DateOnly)>(new CommandDefinition("""
            SELECT id, sha256, external_id, url, coalesce(published_on, (fetched_at AT TIME ZONE 'UTC')::date)
            FROM core.document d WHERE source = @Name AND (reader_version IS NULL
                OR @asks AND (@Again AND (reading->>@Waiting)::int > 0 OR coalesce((reading->>@Known)::int, 0) <> @kept)
                OR @latest AND NOT EXISTS (SELECT FROM core.document n WHERE n.source = d.source AND n.external_id = d.external_id AND n.published_on > d.published_on))
            ORDER BY 5, external_id, sha256
            """, new { source.Name, latest = source.Keeping is not null && !source.Asks, asks = source.Asks, Again, ToRead.Waiting, Known, kept = kept.Count }, cancellationToken: token)))
            .Select(row => (row.Item1, row.Item2, new Edition(row.Item3, row.Item4, row.Item5) { Kept = kept }))];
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
            foreach (var read in source.Read(content, edition).Chunk(20_000))
            {
                var batch = await AnsweredAsync(db, read, Count, token);
                foreach (var rejection in batch.OfType<Rejection>())
                    Count("rejet : " + rejection.Reason, 1);
                foreach (var table in Tables)
                {
                    var rows = batch.Where(row => row.GetType() == table.Row).DistinctBy(row => row.Id(source.Name)).ToArray();
                    if (rows.Length == 0)
                        continue;
                    Count(table.Name, rows.Length);
                    await Database.CopyAsync(db, $"pg_temp.{table.Name}", [.. SharedColumns, .. table.Columns], rows.Select(row => (object?[])
                    [
                        row.Id(source.Name), source.Name, row.Key, row.Hash(source.Name), row.Document == default ? document : row.Document, row.Locator, row.Excerpt, edition.Date, edition.Date,
                        .. Values(row, source.Name)
                    ]), token);
                }
            }

        await Withdrawals.PurgeReadAsync(db, transaction, "pg_temp", token);
        foreach (var table in Tables)
        {
            var columns = string.Join(", ", [.. SharedColumns, .. table.Columns]);
            // Le site lit ces deux tables sans copie : une ligne nouvelle attend le calcul suivant pour y paraître.
            // Une ligne remplacée que la source rétablit redevient nouvelle.
            var (since, next, again) = table.Name is "activity" or "participation" ? (", since_build", ", (SELECT coalesce(max(id), 0) + 1 FROM core.build)",
                ", since_build = CASE WHEN kept.until_build IS NULL THEN kept.since_build ELSE excluded.since_build END, until_build = NULL") : ("", "", "");
            // La preuve gardée est celle de l'édition la plus récente. À date égale, la plus petite l'emporte.
            await db.ExecuteAsync(new CommandDefinition($"""
                INSERT INTO core.{table.Name} AS kept ({columns}{since})
                SELECT DISTINCT ON (id) {columns}{next} FROM pg_temp.{table.Name} ORDER BY id, locator COLLATE "C"
                ON CONFLICT (id) DO UPDATE SET
                    first_seen = least(kept.first_seen, excluded.first_seen),
                    last_seen = greatest(kept.last_seen, excluded.last_seen),
                    (document_id, locator, excerpt) = (SELECT v.document_id, v.locator, v.excerpt FROM (VALUES
                        (kept.last_seen, kept.document_id, kept.locator, kept.excerpt),
                        (excluded.last_seen, excluded.document_id, excluded.locator, excluded.excerpt)) AS v (seen, document_id, locator, excerpt)
                        ORDER BY v.seen DESC, v.document_id LIMIT 1){again}
                """, transaction: transaction, commandTimeout: 0, cancellationToken: token));
        }
        if (source.Asks)
        {
            // Un fait suit la personne qu'il nomme : sa pièce peut être un rectificatif, dans un autre fichier.
            foreach (var table in Tables.Reverse())
                await db.ExecuteAsync(new CommandDefinition($"DELETE FROM core.{table.Name} kept WHERE {(table.Name == "claim" ? "person_id IN (SELECT id FROM core.person_mention WHERE document_id = @document)" : "document_id = @document")} AND NOT EXISTS (SELECT FROM pg_temp.{table.Name} n WHERE n.id = kept.id)",
                    new { document }, transaction, commandTimeout: 0, cancellationToken: token));
            Count(Known, edition.Kept.Count);
        }
        await db.ExecuteAsync(new CommandDefinition(
            "UPDATE core.document SET reader_version = @ReaderVersion, reading = @reading::jsonb WHERE id = @document",
            new { source.ReaderVersion, reading = JsonSerializer.Serialize(counts, Row.JsonOptions), document }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return counts;

        void Count(string kind, int count) => counts[kind] = counts.GetValueOrDefault(kind) + count;
    }

    // Remplace chaque texte par les lignes que donnent ses réponses. S'il en manque une, il garde sa lecture provisoire.
    private async Task<Row[]> AnsweredAsync(NpgsqlConnection db, Row[] batch, Action<string, int> count, CancellationToken token)
    {
        var questions = batch.OfType<ToRead>().SelectMany(t => t.Questions).ToArray();
        if (!batch.OfType<ToRead>().Any())
            return batch;
        var known = (await db.QueryAsync<(string Sha, string State, string? Answer)>(new CommandDefinition("""
            SELECT DISTINCT ON (input_sha256) input_sha256, state, answer::text FROM core.llm_answer
            WHERE input_sha256 = ANY (@shas) AND prompt_version = ANY (@versions) ORDER BY input_sha256, answered_at DESC NULLS LAST, model
            """, new { shas = questions.Select(q => q.Sha256).ToArray(), versions = questions.Select(q => q.PromptVersion).Distinct().ToArray() },
            commandTimeout: 0, cancellationToken: token))).ToDictionary(a => a.Sha);
        return [.. batch.SelectMany(row => row is ToRead text ? Take(text) : [row])];

        IEnumerable<Row> Take(ToRead text)
        {
            count(ToRead.Label + text.Year, 1);
            var answers = text.Questions.Select(q => known.GetValueOrDefault(q.Sha256)).ToArray();
            foreach (var question in text.Questions.Where(q => !known.ContainsKey(q.Sha256)))
                if (missing.Count < MostMissing)
                    missing.Enqueue(question, text.Year);
                else
                    missing.EnqueueDequeue(question, text.Year);
            if (answers.Any(a => a.State is null or "envoyé"))
            {
                count(ToRead.Waiting, 1);
                return text.Meanwhile;
            }
            count((answers.Any(a => a.Answer is null) ? ToRead.Unreadable : ToRead.Read) + text.Year, 1);
            // Sans aucune réponse lisible, la lecture provisoire reste. Avec une partie des réponses, elles valent mieux qu'elle.
            if (answers.All(a => a.Answer is null))
                return text.Meanwhile;
            return text.Rows(answers.Where(a => a.Answer is not null).Select(a => JsonElement.Parse(a.Answer!)));
        }
    }

    // Même ordre que les colonnes de Tables.
    private static object?[] Values(Row row, string source) => row switch
    {
        PersonMention p => [p.RawName, p.GivenNames, p.FamilyName, p.UsageName, p.Civility, p.Birth, new Json(p.IdentifiersJson), new Json(p.AttributesJson)],
        OrgMention o => [o.Label, o.Kind, new Json(o.IdentifiersJson), new Json(o.AttributesJson)],
        Claim c => [c.Kind, c.Person?.Id(source), c.Org?.Id(source), c.OtherPerson?.Id(source), c.OtherOrg?.Id(source), c.Title,
            c.Starts?.Raw, c.Starts?.Value, c.Starts?.Precision, c.Ends?.Raw, c.Ends?.Value, c.Ends?.Precision, new Json(c.AttributesJson)],
        Activity a => [a.Kind, a.Title, a.Starts?.Raw, a.Starts?.Value, a.Starts?.Precision, a.Ends?.Raw, a.Ends?.Value, a.Ends?.Precision,
            a.Status, a.Amount, a.Parent?.Id(source), new Json(a.DetailsJson)],
        Participation p => [p.Activity.Id(source), p.Person?.Id(source), p.Org?.Id(source), p.Role, p.Value],
        _ => throw new InvalidOperationException()
    };
}
