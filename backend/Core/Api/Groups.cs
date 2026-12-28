using Dapper;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Since : le début du lien. Declared : la dernière déclaration. Head : la tête du groupe, quand la mère directe n'est pas déclarée. Proof : la pièce.
// Left : la dernière édition où figure un lien absent de la plus récente. Aucune pièce n'atteste sa fin.
internal sealed record CompanyShown(Guid Id, string Name, DateOnly? Since, DateOnly? Declared, bool Head, Guid Proof, DateOnly? Left);
internal sealed record CompaniesShown(CompanyShown[] Parents, CompanyShown[] Children);

// La société qui consolide les comptes d'une autre, et celles dont elle consolide les comptes. Un lien sans pièce n'est pas montré.
internal static class Groups
{
    private sealed record Row(bool Parent, Guid Id, string Name, DateOnly? Since, DateOnly? Declared, bool Head, Guid Proof, DateOnly? Left);

    internal static async Task<CompaniesShown?> ReadAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            SELECT * FROM (SELECT DISTINCT ON (e.from_id = @id, o.id) e.from_id = @id AS parent, o.id, o.name, e.starts_on AS since, (c.attributes->>'{Groupes.Updated}')::date AS declared,
                c.attributes->>'{Groupes.Direct}' = 'ultime' AS head, c.id AS proof,
                CASE WHEN e.last_seen < (SELECT max(published_on) FROM core.document WHERE source = '{Groupes.Id}' AND reader_version IS NOT NULL) THEN e.last_seen END AS "left"
            FROM {Database.Live}.edge e JOIN core.claim c ON c.id = e.claim_id JOIN {Database.Live}.org o ON o.id = CASE WHEN e.from_id = @id THEN e.to_id ELSE e.from_id END
            WHERE e.kind = '{Groupes.Kind}' AND @id IN (e.from_id, e.to_id)
            ORDER BY e.from_id = @id, o.id, e.last_seen DESC, c.id) seen ORDER BY parent, "left" DESC NULLS FIRST, name, id
            """, new { id }, cancellationToken: token))).ToArray();
        return new(Side(true), Side(false));

        CompanyShown[] Side(bool parent) => [.. rows.Where(r => r.Parent == parent).Select(r => new CompanyShown(r.Id, r.Name, r.Since, r.Declared, r.Head, r.Proof, r.Left))];
    }
}
