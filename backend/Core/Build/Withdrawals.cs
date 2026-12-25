using Dapper;
using Npgsql;

namespace Demotrack.Core.Build;

// Le retrait d'une clé : effacée des données lues, puis des versions en ligne et précédente.
internal static class Withdrawals
{
    // Une clé retire aussi ses sous-clés : « a » retire « a:1 », les lignes d'une même déclaration par exemple.
    private const string Withdrawn = """
        EXISTS (SELECT FROM core.withdrawal w WHERE w.source = t.source
            AND (w.record_key = t.record_key OR starts_with(t.record_key, w.record_key || ':')))
        """;

    // Rend le nombre de preuves et de mentions retirées de la version en ligne.
    internal static async Task<int> WithdrawAsync(NpgsqlDataSource database, string source, string key, string reason, DateTimeOffset now,
        CancellationToken token)
    {
        await using var db = await database.OpenConnectionAsync(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        await LockAsync(db, transaction, token);
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO core.withdrawal (source, record_key, reason, withdrawn_at) VALUES (@source, @key, @reason, @now)
            ON CONFLICT (source, record_key) DO NOTHING
            """, new { source, key, reason, now }, transaction, cancellationToken: token));
        await PurgeReadAsync(db, transaction, token);
        var removed = await PurgeBuiltAsync(db, transaction, Database.Live, token);
        await transaction.CommitAsync(token);
        return removed;
    }

    // Un retrait et une publication ne se croisent pas : l'un attend la fin de l'autre.
    internal static Task LockAsync(NpgsqlConnection db, NpgsqlTransaction transaction, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("LOCK TABLE core.withdrawal IN SHARE ROW EXCLUSIVE MODE", transaction: transaction,
            commandTimeout: 0, cancellationToken: token));

    // Ce que disent les pièces. Appelé aussi après chaque lecture : une clé retirée ne revient pas.
    internal static Task PurgeReadAsync(NpgsqlConnection db, NpgsqlTransaction transaction, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition($"""
            CREATE TEMP TABLE gone ON COMMIT DROP AS
                SELECT id FROM core.person_mention t WHERE {Withdrawn}
                UNION ALL SELECT id FROM core.org_mention t WHERE {Withdrawn}
                UNION ALL SELECT id FROM core.activity t WHERE {Withdrawn};
            DELETE FROM core.participation t WHERE {Withdrawn}
                OR person_id IN (SELECT id FROM gone) OR org_id IN (SELECT id FROM gone) OR activity_id IN (SELECT id FROM gone);
            DELETE FROM core.claim t WHERE {Withdrawn}
                OR person_id IN (SELECT id FROM gone) OR org_id IN (SELECT id FROM gone)
                OR other_person_id IN (SELECT id FROM gone) OR other_org_id IN (SELECT id FROM gone);
            UPDATE core.activity SET parent_id = NULL WHERE parent_id IN (SELECT id FROM gone);
            DELETE FROM core.activity WHERE id IN (SELECT id FROM gone);
            DELETE FROM core.person_mention WHERE id IN (SELECT id FROM gone);
            DELETE FROM core.org_mention WHERE id IN (SELECT id FROM gone);
            DROP TABLE gone;
            """, transaction: transaction, commandTimeout: 0, cancellationToken: token));

    // Une version calculée : les preuves de la clé, puis ce qui reste sans preuve.
    internal static async Task<int> PurgeBuiltAsync(NpgsqlConnection db, NpgsqlTransaction transaction, string schema, CancellationToken token)
    {
        var removed = await ExecuteAsync($"""
            DELETE FROM {schema}.edge e USING {schema}.episode_evidence t WHERE e.claim_id = t.claim_id AND {Withdrawn};
            -- Un renvoi entre homonymes repose sur toutes les mentions des deux fiches : le prochain calcul le rétablit s'il tient encore.
            DELETE FROM {schema}.edge e USING {schema}.person_member t WHERE t.person_id IN (e.from_id, e.to_id)
                AND e.episode_id IS NULL AND e.claim_id IS NULL AND {Withdrawn};
            DELETE FROM {schema}.episode_evidence t WHERE {Withdrawn};
            DELETE FROM {schema}.person_member t WHERE {Withdrawn};
            DELETE FROM {schema}.org_member t WHERE {Withdrawn};
            """);
        if (removed > 0)
            await ExecuteAsync($"""
                CREATE TEMP TABLE emptied ON COMMIT DROP AS
                    SELECT id FROM {schema}.person p WHERE NOT EXISTS (SELECT FROM {schema}.person_member WHERE person_id = p.id)
                    UNION ALL SELECT id FROM {schema}.org o WHERE NOT EXISTS (SELECT FROM {schema}.org_member WHERE org_id = o.id);
                CREATE TEMP TABLE unproven ON COMMIT DROP AS SELECT id FROM {schema}.episode e
                    WHERE NOT EXISTS (SELECT FROM {schema}.episode_evidence WHERE episode_id = e.id)
                        OR person_id IN (SELECT id FROM emptied) OR org_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.edge WHERE episode_id IN (SELECT id FROM unproven)
                    OR from_id IN (SELECT id FROM emptied) OR to_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.episode_evidence WHERE episode_id IN (SELECT id FROM unproven);
                DELETE FROM {schema}.episode WHERE id IN (SELECT id FROM unproven);
                DELETE FROM {schema}.search_entry WHERE entity_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.person_redirect WHERE person_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.org_redirect WHERE org_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.person WHERE id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.org WHERE id IN (SELECT id FROM emptied);
                DROP TABLE emptied, unproven;
                """);
        return removed;

        Task<int> ExecuteAsync(string sql) => db.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, commandTimeout: 0, cancellationToken: token));
    }
}
