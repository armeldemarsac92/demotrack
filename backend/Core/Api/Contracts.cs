using System.Text.Json;
using Dapper;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Id est vide quand aucune fiche ne porte ce numéro : restent le numéro, et le nom si le fichier le donne.
internal sealed record PartyShown(Guid? Id, string? Name, string Number);
internal sealed record ChangeShown(DateShown? Date, string? Subject, string? Amount, string? Months, string? Holders);
internal sealed record ContractShown(string Key, string Number, string Subject, DateShown? Date, decimal? Amount, string? Months, string? Nature, string? Procedure, PartyShown[] Buyers, PartyShown[] Holders, ChangeShown[] Changes, string Locator, string File);
// Median : le montant du milieu. Year est vide quand la date publiée est impossible.
internal sealed record YearShown(int? Year, long Count, decimal? Median);
// Years : les marchés de la liste demandée, par année de notification. Awarded et Won : les marchés passés par l'organisme, et ceux qu'il a obtenus. Items : une page de la liste demandée.
internal sealed record ContractsShown(string Name, long Awarded, long Won, YearShown[] Years, ContractShown[] Items, FileRead[] Files);

// Les marchés publics où un organisme est acheteur ou titulaire.
internal static class Contracts
{
    private sealed record Row(long Awarded, long Won, Array? Documents, Guid? Id, string? Key, string Number, string Title, string? StartsRaw, DateOnly? StartsOn, string? StartsPrecision, decimal? Amount, string? Months, string? Nature,
        string? Procedure, string? Changes, string Locator, string File);

    internal static async Task<ContractsShown?> ReadAsync(NpgsqlConnection db, Guid asked, bool won, int page, int size, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        // Une date de notification postérieure au fichier est une faute de saisie : elle est montrée, mais ne passe pas en tête.
        const string order = "a.starts_on > a.last_seen, a.starts_on DESC NULLS LAST, a.record_key";
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            WITH taken AS MATERIALIZED (SELECT t.activity_id, t.role, t.document_id FROM core.participation t
                WHERE t.org_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.org_member WHERE org_id = @id)) AND t.role IN ('{Marches.Buyer}', '{Marches.Holder}') AND t.{Ballots.Published}),
            listed AS (SELECT a.* FROM core.activity a WHERE a.id IN (SELECT activity_id FROM taken WHERE role = @role) AND a.kind = '{Marches.Kind}' ORDER BY {order} LIMIT @size OFFSET @skip)
            SELECT n.awarded, n.won, n.documents, a.id, a.record_key AS key, a.details->>'numéro' AS number, a.title, a.starts_raw AS startsRaw, a.starts_on AS startsOn, a.starts_precision AS startsPrecision, a.amount, a.details->>'durée_mois' AS months,
                a.details->>'nature' AS nature, a.details->>'procédure' AS procedure, a.details->>'{Marches.Changes}' AS changes, a.locator, d.url AS file
            FROM (SELECT count(DISTINCT activity_id) FILTER (WHERE role = '{Marches.Buyer}') AS awarded, count(DISTINCT activity_id) FILTER (WHERE role = '{Marches.Holder}') AS won, array_agg(DISTINCT document_id) AS documents FROM taken) n
            LEFT JOIN listed a ON true LEFT JOIN core.document d ON d.id = a.document_id ORDER BY {order}
            """, new { id, role = won ? Marches.Holder : Marches.Buyer, size, skip = (long)(page - 1) * size }, cancellationToken: token))).ToArray();
        var shown = rows.Where(r => r.Id is not null).ToArray();
        var parties = (await db.QueryAsync<(Guid Activity, string Role, Guid? Id, string? Name, string Number)>(new CommandDefinition($"""
            SELECT t.activity_id, t.role, o.id, coalesce(o.name, t.value), replace(m.record_key, ':', ' ') FROM core.participation t JOIN core.org_mention m ON m.id = t.org_id
            LEFT JOIN {Database.Live}.org_member k ON k.mention_id = m.id LEFT JOIN {Database.Live}.org o ON o.id = k.org_id
            WHERE t.activity_id = ANY (@activities) AND t.{Ballots.Published} ORDER BY 4, 5
            """, new { activities = shown.Select(r => r.Id!.Value).ToArray() }, cancellationToken: token))).ToLookup(p => (p.Activity, p.Role), p => new PartyShown(p.Id, p.Name, p.Number));
        // Certains acheteurs écrivent 99 999 999 999 999 € quand le montant n'est pas fixé : une somme ne voudrait rien dire, un montant médian si.
        var years = await db.QueryAsync<YearShown>(new CommandDefinition($"""
            SELECT year, count(*) AS count, percentile_disc(0.5) WITHIN GROUP (ORDER BY amount) AS median
            FROM (SELECT CASE WHEN a.starts_on BETWEEN '1950-01-01' AND a.last_seen THEN extract(year FROM a.starts_on)::int END AS year, a.amount FROM core.activity a WHERE a.kind = '{Marches.Kind}' AND a.id IN (SELECT t.activity_id FROM core.participation t
                WHERE t.org_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.org_member WHERE org_id = @id)) AND t.role = @role AND t.{Ballots.Published})) one
            GROUP BY year ORDER BY year DESC NULLS LAST
            """, new { id, role = won ? Marches.Holder : Marches.Buyer }, cancellationToken: token));
        var name = await db.QuerySingleAsync<string>(new CommandDefinition($"SELECT name FROM {Database.Live}.org WHERE id = @id", new { id }, cancellationToken: token));
        return new(name, rows[0].Awarded, rows[0].Won, [.. years],
            [.. shown.Select(r => new ContractShown(r.Key!, r.Number, r.Title, r.StartsOn is { } on ? new(r.StartsRaw, on, r.StartsPrecision!) : null, r.Amount, r.Months, r.Nature, r.Procedure,
                [.. parties[(r.Id!.Value, Marches.Buyer)]], [.. parties[(r.Id!.Value, Marches.Holder)]], Changes(r.Changes), r.Locator, r.File))],
            await Amendments.FilesAsync(db, rows[0].Documents, token));

        static ChangeShown[] Changes(string? json) => json is null ? [] : [.. JsonSerializer.Deserialize<ContractChange[]>(json)!.Select(c =>
            new ChangeShown(SourceDate.Parse(c.Date) is { Value: { } day, Precision: { } precision } date ? new(date.Raw, day, precision) : null, c.Subject, c.Amount, c.Months, c.Holders))];
    }
}
