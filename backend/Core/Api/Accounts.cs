using Dapper;
using Demotrack.Core.Build;
using Demotrack.Core.Reading;
using Demotrack.Core.Sources;
using Npgsql;

namespace Demotrack.Core.Api;

// Name : le nom écrit dans le dépôt. Closed : la clôture de l'exercice.
internal sealed record AccountShown(Guid Id, string Name, DateShown Closed, string Source, string Url, string Locator);
internal sealed record AccountsShown(AccountShown[] Items, FileRead[] Files);

// Les comptes déposés par un organisme : ils prouvent qu'il existait à cette date, et sous quel nom.
internal static class Accounts
{
    private sealed record Row(Guid Id, string Name, string Raw, DateOnly On, string Precision, string Source, string Url, string Locator, Guid Document);

    internal static async Task<AccountsShown?> ReadAsync(NpgsqlConnection db, Guid asked, CancellationToken token)
    {
        if (await Reads.CurrentAsync(db, "org", asked, token) is not { } id)
            return null;
        var rows = (await db.QueryAsync<Row>(new CommandDefinition($"""
            SELECT a.id, a.title AS name, a.starts_raw AS raw, a.starts_on AS "on", a.starts_precision AS precision, a.source, a.details->>'page' AS url, a.locator, a.document_id AS document FROM core.activity a WHERE a.status IS DISTINCT FROM '{Activity.Cancelled}' AND a.id IN (SELECT activity_id FROM core.participation
                WHERE org_id = ANY (ARRAY(SELECT mention_id FROM {Database.Live}.org_member WHERE org_id = @id)) AND role = '{Deposit.Depositor}' AND {Ballots.Published}) ORDER BY a.starts_on DESC, a.source, a.title
            """, new { id }, cancellationToken: token))).ToArray();
        return new([.. rows.Select(r => new AccountShown(r.Id, r.Name, new(r.Raw, r.On, r.Precision), r.Source, r.Url, r.Locator))], await Amendments.FilesAsync(db, rows.Select(r => r.Document).Distinct().ToArray(), token));
    }
}
