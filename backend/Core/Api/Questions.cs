using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Days : le délai de la réponse ou, sans réponse, le temps écoulé depuis la question. Vide si elle a été retirée.
internal sealed record QuestionShown(Guid Id, string Key, string Number, string Title, string? Type, string? Theme, string? Minister, DateShown? Asked, DateShown? Closed, string? Status, bool Waiting, int? Days, string Source, string Url);
// Total : les questions retenues par la recherche. Unanswered : celles qui attendent une réponse.
internal sealed record QuestionsShown(string Name, long Total, long Unanswered, QuestionShown[] Items, FileRead[] Files);

// Les questions d'un élu au Gouvernement, de la plus récente à la plus ancienne.
internal static class Questions
{
    private sealed record Row(long Total, long Unanswered, Array? Documents, Guid? Id, string? Key, string Number, string Title, string? Type, string? Theme, string? Minister, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision,
        string? EndsRaw, DateOnly? EndsOn, string? EndsPrecision, string? Status, string Source, string Url);

    // today : le jour de la visite. Une question attend toujours, même si les fichiers n'ont pas changé.
    internal static async Task<QuestionsShown?> ReadAsync(NpgsqlConnection db, Guid asked, bool waiting, Wanted wanted, int page, int size, DateOnly today, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH taken AS MATERIALIZED ({Votes.Taken($"'{QuestionsAssemblee.Asker}'")}),
            matched AS MATERIALIZED (SELECT a.* FROM taken t JOIN core.activity a ON a.id = t.activity_id WHERE {Wanted.Matches("concat_ws(' ', a.title, a.details->>'thème', a.details->>'ministre')", "a.starts_on")}),
            listed AS (SELECT * FROM matched WHERE NOT @waiting OR status = '{QuestionsAssemblee.Waiting}' ORDER BY starts_on DESC NULLS LAST, record_key DESC LIMIT @size OFFSET @skip)
            SELECT n.total, n.unanswered, (SELECT array_agg(DISTINCT document_id) FROM taken) AS documents, a.id, a.record_key AS key, a.details->>'numéro' AS number, a.title, a.details->>'type' AS type, a.details->>'thème' AS theme, a.details->>'ministre' AS minister,
                a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.ends_raw AS endsRaw, a.ends_on AS endsOn, a.ends_precision AS endsPrecision, a.status, a.source, a.details->>'page' AS url
            FROM (SELECT count(*) AS total, count(*) FILTER (WHERE status = '{QuestionsAssemblee.Waiting}') AS unanswered FROM matched) n LEFT JOIN listed a ON true ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC
            """, new { id, words = wanted.Words, from = wanted.From, to = wanted.To, waiting, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows[0].Total, rows[0].Unanswered, [.. rows.Where(r => r.Key is not null).Select(r => new QuestionShown(r.Id!.Value, r.Key!, r.Number, r.Title, r.Type, r.Theme, r.Minister,
            r.StartsOn is { } start ? new(r.StartsRaw, start, r.StartsPrecision!) : null, r.EndsOn is { } end ? new(r.EndsRaw, end, r.EndsPrecision!) : null, r.Status, r.Status == QuestionsAssemblee.Waiting,
            r.StartsOn is not { } from ? null : (r.Status == QuestionsAssemblee.Waiting ? today : r.Status == QuestionsAssemblee.Answered ? r.EndsOn : null) is { } until && until >= from ? until.DayNumber - from.DayNumber : null, r.Source, r.Url))],
            await Amendments.FilesAsync(db, rows[0].Documents, token));
    }
}
