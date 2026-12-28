using Dapper;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Bill : le texte modifié, vide quand la source ne donne pas son titre. Url : la page officielle, si elle est connue.
internal sealed record AmendmentShown(Guid Id, string Key, string Title, string? Place, DateShown? Date, string? Status, string? Url, string? Bill, string? BillUrl)
{
    // Le jour de la décision, quand la source le donne.
    public DateOnly? Decided { get; init; }
    // Pour un sous-amendement : l'amendement qu'il modifie, avec sa page officielle.
    public bool Under { get; init; }
    public string? Parent { get; init; }
    public string? ParentUrl { get; init; }
}
// Authored et Cosigned : les deux totaux. Items : une page de la liste demandée, du plus récent au plus ancien.
internal sealed record AmendmentsShown(string Name, long Authored, long Cosigned, AmendmentShown[] Items, FileRead[] Files);
// Le dernier fichier lu de chaque assemblée où la personne a signé.
internal sealed record FileRead(string Source, string License, DateOnly? EditionOn, DateOnly CheckedOn, string File, string Sha256);

// Les amendements qu'une personne a déposés ou cosignés. Le Gouvernement signe en son nom : ses amendements n'ont pas d'auteur ici.
internal static class Amendments
{
    private sealed record Row(long Authored, long Cosigned, Array? Documents, Guid? Id, string? Key, string Title, string? Place, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string? Url, string? Bill, string? BillUrl, string? Decided, bool Under, string? Parent, string? ParentUrl);

    internal static async Task<AmendmentsShown?> ReadAsync(NpgsqlConnection db, Guid asked, bool cosigned, string? outcome, Wanted wanted, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH taken AS MATERIALIZED ({Votes.Taken($"'{AmendementsAssemblee.Author}', '{AmendementsAssemblee.Cosigner}'")}),
            matched AS MATERIALIZED (SELECT a.*, t.role, b.title AS bill, b.url AS billUrl FROM taken t JOIN core.activity a ON a.id = t.activity_id
                LEFT JOIN LATERAL (SELECT title, details->>'page' AS url FROM core.activity WHERE source = a.source AND record_key = a.details->>'{AmendementsAssemblee.BillKey}' AND {Ballots.Published} ORDER BY last_seen DESC, id LIMIT 1) b ON true
                WHERE {Wanted.Matches("concat_ws(' ', a.title, a.details->>'article', b.title)", "a.starts_on")}
                    -- « Adopté » réunit « Adopté avec modification » et « Adopté - vote unique ».
                    AND (@outcome::text IS NULL OR starts_with(a.status, @outcome))),
            listed AS (SELECT * FROM matched WHERE role = @role ORDER BY starts_on DESC NULLS LAST, record_key DESC LIMIT @size OFFSET @skip)
            SELECT n.authored, n.cosigned, (SELECT array_agg(DISTINCT document_id) FROM taken) AS documents, a.id, a.record_key AS key, a.title, a.details->>'article' AS place, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision,
                a.status, a.details->>'page' AS url, a.bill, a.billUrl, a.details->>'{AmendementsAssemblee.Decided}' AS decided, coalesce(a.details ? '{AmendementsAssemblee.ParentKey}', false) AS under, u.title AS parent, u.url AS parentUrl
            FROM (SELECT count(*) FILTER (WHERE role = '{AmendementsAssemblee.Author}') AS authored, count(*) FILTER (WHERE role = '{AmendementsAssemblee.Cosigner}') AS cosigned FROM matched) n LEFT JOIN listed a ON true
                LEFT JOIN LATERAL (SELECT title, details->>'page' AS url FROM core.activity WHERE source = a.source AND record_key = a.details->>'{AmendementsAssemblee.ParentKey}' AND {Ballots.Published} ORDER BY last_seen DESC, id LIMIT 1) u ON true
            ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC
            """, new { id, words = wanted.Words, from = wanted.From, to = wanted.To, role = cosigned ? AmendementsAssemblee.Cosigner : AmendementsAssemblee.Author, outcome = string.IsNullOrWhiteSpace(outcome) ? null : outcome, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows[0].Authored, rows[0].Cosigned,
            [.. rows.Where(r => r.Key is not null).Select(r => new AmendmentShown(r.Id!.Value, r.Key!, r.Title, r.Place, r.StartsOn is { } on ? new(r.StartsRaw, on, r.StartsPrecision!) : null, r.Status, r.Url, r.Bill, r.BillUrl)
                { Decided = SourceDate.Parse(r.Decided)?.Value, Under = r.Under, Parent = r.Parent, ParentUrl = r.ParentUrl })], await FilesAsync(db, rows[0].Documents, token));
    }

    // Le fichier le plus récent de chaque source, parmi ceux qui portent ces lignes.
    internal static async Task<FileRead[]> FilesAsync(NpgsqlConnection db, Array? documents, CancellationToken token) => [.. await db.QueryAsync<FileRead>(new CommandDefinition("""
        SELECT DISTINCT ON (source) source, license, published_on AS editionOn, (checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, url AS file, sha256 FROM core.document
        WHERE id = ANY (@documents) ORDER BY source, published_on DESC NULLS LAST, id
        """, new { documents = (Guid[]?)documents ?? [] }, cancellationToken: token))];
}
