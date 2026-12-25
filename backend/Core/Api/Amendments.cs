using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Bill : le texte modifié, vide quand la source ne donne pas son titre.
internal sealed record AmendmentShown(string Key, string Title, string? Place, DateShown? Date, string? Status, string Url, string? Bill, string? BillUrl);
// Authored et Cosigned : les deux totaux. Items : une page de la liste demandée, du plus récent au plus ancien.
internal sealed record AmendmentsShown(string Name, long Authored, long Cosigned, AmendmentShown[] Items, string Source, string License, DateOnly? EditionOn, DateOnly CheckedOn, string File, string Sha256);

// Les amendements qu'une personne a déposés ou cosignés. Le Gouvernement signe en son nom : ses amendements n'ont pas d'auteur ici.
internal static class Amendments
{
    private sealed record Row(string Key, string Title, string? Place, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, string? Status, string Url, string? Bill, string? BillUrl);

    internal static async Task<AmendmentsShown?> ReadAsync(NpgsqlConnection db, Guid asked, bool cosigned, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "person", asked, token) is not { } id)
            return null;
        // Un amendement corrigé garde sa clé : sa version la plus récente l'emporte.
        const string signed = $"""
            WITH signed AS MATERIALIZED (SELECT DISTINCT ON (t.record_key) t.activity_id, t.role FROM core.participation t
                WHERE t.person_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.person_member WHERE person_id = @id)) AND t.role IN ('{AmendementsAssemblee.Author}', '{AmendementsAssemblee.Cosigner}') AND t.{Ballots.Published}
                ORDER BY t.record_key, t.last_seen DESC, t.id)
            """;
        var totals = (await db.QueryAsync<(string Role, long Count)>(new CommandDefinition($"{signed} SELECT role, count(*) FROM signed GROUP BY role", new { id }, cancellationToken: token))).ToDictionary(t => t.Role, t => t.Count);
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.person WHERE id = @id", new { id }, cancellationToken: token));
        var rows = await db.QueryAsync<Row>(new CommandDefinition($"""
            {signed}, listed AS (SELECT a.* FROM signed s JOIN core.activity a ON a.id = s.activity_id WHERE s.role = @role ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC LIMIT @size OFFSET @skip)
            SELECT a.record_key AS key, a.title, a.details->>'article' AS place, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.status, a.details->>'page' AS url, b.title AS bill, b.details->>'page' AS billUrl
            FROM listed a LEFT JOIN LATERAL (SELECT title, details FROM core.activity WHERE source = a.source AND record_key = a.details->>'{AmendementsAssemblee.BillKey}' AND {Ballots.Published} ORDER BY last_seen DESC, id LIMIT 1) b ON true
            ORDER BY a.starts_on DESC NULLS LAST, a.record_key DESC
            """, new { id, role = cosigned ? AmendementsAssemblee.Cosigner : AmendementsAssemblee.Author, size, skip = (long)(page - 1) * size }, cancellationToken: token));
        var file = await db.QueryFirstOrDefaultAsync<(string Source, string License, DateOnly? EditionOn, DateOnly CheckedOn, string File, string Sha256)>(new CommandDefinition("""
            SELECT source, license, published_on, (checked_at AT TIME ZONE 'Europe/Paris')::date, url, sha256 FROM core.document
            WHERE source = @source AND external_id = '17' AND reader_version IS NOT NULL ORDER BY published_on DESC NULLS LAST, id LIMIT 1
            """, new { source = AmendementsAssemblee.Id }, cancellationToken: token));
        return new(name, totals.GetValueOrDefault(AmendementsAssemblee.Author), totals.GetValueOrDefault(AmendementsAssemblee.Cosigner),
            [.. rows.Select(r => new AmendmentShown(r.Key, r.Title, r.Place, r.StartsOn is { } on ? new(r.StartsRaw, on, r.StartsPrecision!) : null, r.Status, r.Url, r.Bill, r.BillUrl))],
            file.Source, file.License, file.EditionOn, file.CheckedOn, file.File, file.Sha256);
    }
}
