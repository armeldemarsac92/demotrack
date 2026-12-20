using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal static class RecusalProjection
{
    internal static async Task RecoverAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        if (await db.ExecuteScalarAsync<bool>(new CommandDefinition(
            "DELETE FROM operations.recusal_recovery WHERE pending RETURNING true", transaction: tx, cancellationToken: token)))
            await RefreshAsync(db, tx, null, token);
        await tx.CommitAsync(token);
    }

    internal static async Task RefreshAsync(NpgsqlConnection db, NpgsqlTransaction tx, string? source, CancellationToken token)
    {
        var repository = new RecusalRepository(db, tx, token);
        if (source is not null && !await repository.HasActsAsync(source))
            return;

        var members = await repository.ReadAsync();
        // A withheld article can only attest withdrawal keys. Removing it can
        // disambiguate another key, so recheck until no more witnesses are lost.
        RecusalResolution[] decisions;
        while (true)
        {
            decisions = RecusalResolution.Resolve(members);
            var withdrawn = await repository.HonorWithdrawalsAsync(decisions);
            var surviving = members.Where(item => item.Act.ProofId != 0 && !withdrawn.Contains(item.Act.ProofId)).ToArray();
            if (surviving.Length == members.Length)
                break;
            members = surviving;
        }
        await repository.SaveAsync(decisions);
    }
}
