using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Bill : le texte modifié, vide quand la source ne donne pas son titre.
internal sealed record AmendmentShown(string Key, string Title, string? Place, DateShown? Date, string? Status, string Url, string? Bill, string? BillUrl);
// Authored et Cosigned : les deux totaux. Items : une page de la liste demandée, du plus récent au plus ancien.
internal sealed record AmendmentsShown(string Name, long Authored, long Cosigned, AmendmentShown[] Items, FileRead[] Files);
// Le dernier fichier lu de chaque assemblée où la personne a signé.
internal sealed record FileRead(string Source, string License, DateOnly? EditionOn, DateOnly CheckedOn, string File, string Sha256);

// Les amendements qu'une personne a déposés ou cosignés. Le Gouvernement signe en son nom : ses amendements n'ont pas d'auteur ici.
internal static class Amendments
{
    private sealed record Row(long Authored, long Cosigned, Array? Documents, string? Key, string Title, string? Place, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string Url, string? Bill, string? BillUrl);

    internal static async Task<AmendmentsShown?> ReadAsync(NpgsqlConnection db, Guid asked, bool cosigned, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        // Un amendement corrigé garde sa clé : sa version la plus récente l'emporte.
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH signed AS MATERIALIZED (SELECT DISTINCT ON (t.record_key) t.activity_id, t.role, t.document_id FROM core.participation t
                WHERE t.person_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.person_member WHERE person_id = @id)) AND t.role IN ('{AmendementsAssemblee.Author}', '{AmendementsAssemblee.Cosigner}') AND t.{Ballots.Published}
                ORDER BY t.record_key, t.last_seen DESC, t.id),
            listed AS (SELECT a.* FROM signed s JOIN core.activity a ON a.id = s.activity_id WHERE s.role = @role ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC LIMIT @size OFFSET @skip)
            SELECT n.authored, n.cosigned, n.documents, a.record_key AS key, a.title, a.details->>'article' AS place, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.status, a.details->>'page' AS url, b.title AS bill, b.details->>'page' AS billUrl
            FROM (SELECT count(*) FILTER (WHERE role = '{AmendementsAssemblee.Author}') AS authored, count(*) FILTER (WHERE role = '{AmendementsAssemblee.Cosigner}') AS cosigned, array_agg(DISTINCT document_id) AS documents FROM signed) n LEFT JOIN listed a ON true
            LEFT JOIN LATERAL (SELECT title, details FROM core.activity WHERE source = a.source AND record_key = a.details->>'{AmendementsAssemblee.BillKey}' AND {Ballots.Published} ORDER BY last_seen DESC, id LIMIT 1) b ON true
            ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC
            """, new { id, role = cosigned ? AmendementsAssemblee.Cosigner : AmendementsAssemblee.Author, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows[0].Authored, rows[0].Cosigned,
            [.. rows.Where(r => r.Key is not null).Select(r => new AmendmentShown(r.Key!, r.Title, r.Place, r.StartsOn is { } on ? new(r.StartsRaw, on, r.StartsPrecision!) : null, r.Status, r.Url, r.Bill, r.BillUrl))], await FilesAsync(db, rows[0].Documents, token));
    }

    // Le fichier le plus récent de chaque source, parmi ceux qui portent ces lignes.
    internal static async Task<FileRead[]> FilesAsync(NpgsqlConnection db, Array? documents, CancellationToken token) => [.. await db.QueryAsync<FileRead>(new CommandDefinition("""
        SELECT DISTINCT ON (source) source, license, published_on AS editionOn, (checked_at AT TIME ZONE 'Europe/Paris')::date AS checkedOn, url AS file, sha256 FROM core.document
        WHERE id = ANY (@documents) ORDER BY source, published_on DESC NULLS LAST, id
        """, new { documents = (Guid[]?)documents ?? [] }, cancellationToken: token))];
}
