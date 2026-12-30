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
        // Un lien ou un rôle compte toutes ses activités : sans celle-ci, il est à recalculer. La clé retirée est celle de la participation, de l'activité ou de la personne citée.
        var links = await db.ExecuteAsync(new CommandDefinition($"""
            CREATE TEMP TABLE withdrawn ON COMMIT DROP AS SELECT DISTINCT a.kind, coalesce(p.person_id, o.org_id) AS card
                FROM core.participation t JOIN core.activity a ON a.id = t.activity_id
                LEFT JOIN {Database.Live}.person_member p ON p.mention_id = t.person_id LEFT JOIN {Database.Live}.org_member o ON o.mention_id = t.org_id
                WHERE {Withdrawn} OR t.activity_id IN (SELECT id FROM core.activity t WHERE {Withdrawn})
                    OR t.person_id IN (SELECT id FROM core.person_mention t WHERE {Withdrawn}) OR t.org_id IN (SELECT id FROM core.org_mention t WHERE {Withdrawn});
            DELETE FROM {Database.Live}.edge e USING withdrawn g WHERE e.activity_id IS NOT NULL AND e.kind = g.kind AND g.card IN (e.from_id, e.to_id);
            DELETE FROM {Database.Live}.role_held r USING withdrawn g WHERE r.kind = g.kind AND r.card_id = g.card;
            DROP TABLE withdrawn
            """, transaction: transaction, commandTimeout: 0, cancellationToken: token));
        await PurgeReadAsync(db, transaction, "core", token);
        var removed = links + await PurgeBuiltAsync(db, transaction, Database.Live, token);
        await transaction.CommitAsync(token);
        return removed;
    }

    // Un retrait et une publication ne se croisent pas : l'un attend la fin de l'autre.
    internal static Task LockAsync(NpgsqlConnection db, NpgsqlTransaction transaction, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("LOCK TABLE core.withdrawal IN SHARE ROW EXCLUSIVE MODE", transaction: transaction,
            commandTimeout: 0, cancellationToken: token));

    // Ce que disent les pièces : dans la base, ou parmi les lignes d'un fichier avant de les y écrire. Une clé retirée ne revient pas.
    internal static Task PurgeReadAsync(NpgsqlConnection db, NpgsqlTransaction transaction, string schema, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition($"""
            CREATE TEMP TABLE gone ON COMMIT DROP AS
                SELECT id FROM {schema}.person_mention t WHERE {Withdrawn}
                UNION ALL SELECT id FROM {schema}.org_mention t WHERE {Withdrawn}
                UNION ALL SELECT id FROM {schema}.activity t WHERE {Withdrawn};
            DELETE FROM {schema}.participation t WHERE {Withdrawn}
                OR person_id IN (SELECT id FROM gone) OR org_id IN (SELECT id FROM gone) OR activity_id IN (SELECT id FROM gone);
            DELETE FROM {schema}.claim t WHERE {Withdrawn}
                OR person_id IN (SELECT id FROM gone) OR org_id IN (SELECT id FROM gone)
                OR other_person_id IN (SELECT id FROM gone) OR other_org_id IN (SELECT id FROM gone);
            UPDATE {schema}.activity SET parent_id = NULL WHERE parent_id IN (SELECT id FROM gone);
            DELETE FROM {schema}.activity WHERE id IN (SELECT id FROM gone);
            DELETE FROM {schema}.person_mention WHERE id IN (SELECT id FROM gone);
            DELETE FROM {schema}.org_mention WHERE id IN (SELECT id FROM gone);
            DROP TABLE gone;
            """, transaction: transaction, commandTimeout: 0, cancellationToken: token));

    // Une version calculée : les preuves de la clé, puis ce qui reste sans preuve.
    internal static async Task<int> PurgeBuiltAsync(NpgsqlConnection db, NpgsqlTransaction transaction, string schema, CancellationToken token)
    {
        await ExecuteAsync($"""
            CREATE TEMP TABLE touched ON COMMIT DROP AS
                SELECT person_id AS id FROM {schema}.person_member t WHERE {Withdrawn}
                UNION SELECT e.person_id FROM {schema}.episode_evidence t JOIN {schema}.episode e ON e.id = t.episode_id WHERE {Withdrawn}
                UNION SELECT org_id FROM {schema}.org_member t WHERE {Withdrawn}
                UNION SELECT from_id FROM {schema}.edge t WHERE kind = 'changement de nom' AND {Withdrawn};
            """);
        var removed = await ExecuteAsync($"""
            -- Une activité partagée s'efface aussi avec la participation de l'un des deux : sa clé commence par celle de l'activité.
            DELETE FROM {schema}.edge t WHERE {Withdrawn} OR activity_id IS NOT NULL
                AND EXISTS (SELECT FROM core.withdrawal w WHERE w.source = t.source AND starts_with(w.record_key, t.record_key || ':'));
            DELETE FROM {schema}.edge e USING {schema}.org_member t WHERE t.org_id IN (e.from_id, e.to_id) AND e.activity_id IS NOT NULL AND {Withdrawn};
            -- Un renvoi entre homonymes, ou une activité partagée, repose sur toutes les mentions des deux fiches : le prochain calcul le rétablit s'il tient encore.
            DELETE FROM {schema}.edge e USING {schema}.person_member t WHERE t.person_id IN (e.from_id, e.to_id)
                AND e.episode_id IS NULL AND e.claim_id IS NULL AND {Withdrawn};
            DELETE FROM {schema}.episode_evidence t WHERE {Withdrawn};
            DELETE FROM {schema}.person_member t WHERE {Withdrawn};
            DELETE FROM {schema}.org_member t WHERE {Withdrawn};
            """);
        await ExecuteAsync($"""
            UPDATE {schema}.org SET sector = NULL, sector_level = NULL, sector_reason = NULL, sector_proof = NULL
            WHERE NOT EXISTS (SELECT FROM core.org_mention WHERE id = sector_proof) AND sector_proof IS NOT NULL
            """);
        if (removed > 0)
            await ExecuteAsync($"""
                -- Une mention sans nom, un vote par exemple, ne suffit pas à garder une fiche.
                CREATE TEMP TABLE emptied ON COMMIT DROP AS
                    SELECT id FROM {schema}.person p WHERE NOT EXISTS (SELECT FROM {schema}.person_member k WHERE k.person_id = p.id
                        AND NOT EXISTS (SELECT FROM core.person_mention WHERE id = k.mention_id AND raw_name = ''))
                    UNION ALL SELECT id FROM {schema}.org o WHERE NOT EXISTS (SELECT FROM {schema}.org_member k WHERE k.org_id = o.id
                        AND NOT EXISTS (SELECT FROM core.org_mention WHERE id = k.mention_id AND label = ''));
                CREATE TEMP TABLE unproven ON COMMIT DROP AS SELECT id FROM {schema}.episode e
                    WHERE NOT EXISTS (SELECT FROM {schema}.episode_evidence WHERE episode_id = e.id)
                        OR person_id IN (SELECT id FROM emptied) OR org_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.edge WHERE episode_id IN (SELECT id FROM unproven)
                    OR from_id IN (SELECT id FROM emptied) OR to_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.episode_evidence WHERE episode_id IN (SELECT id FROM unproven);
                DELETE FROM {schema}.episode WHERE id IN (SELECT id FROM unproven);
                DELETE FROM {schema}.role_held WHERE card_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.search_entry WHERE entity_id IN (SELECT id FROM emptied);
                -- Une fiche qui garde d'autres pièces ne se cherche plus que par ce qu'elles disent.
                DELETE FROM {schema}.search_entry s WHERE kind = 'organisme' AND entity_id IN (SELECT id FROM touched)
                    AND NOT EXISTS (SELECT FROM {schema}.edge e WHERE e.from_id = s.entity_id AND e.kind = 'changement de nom' AND {Plain("s.text")} = {Plain("e.label")})
                    AND NOT EXISTS (SELECT FROM {schema}.org_member k JOIN core.org_mention m ON m.id = k.mention_id
                        WHERE k.org_id = s.entity_id AND {Plain("s.text")} IN ({Plain("m.label")}, {Plain("m.attributes->>'sigle'")}, {Plain("m.attributes->>'anciens_noms'")}));
                DELETE FROM {schema}.search_entry s WHERE kind = 'personne' AND entity_id IN (SELECT id FROM touched)
                    AND NOT EXISTS (SELECT FROM {schema}.episode e LEFT JOIN {schema}.org o ON o.id = e.org_id
                        WHERE e.person_id = s.entity_id AND {Plain("s.text")} = {Plain("concat(e.title, ', ' || o.name)")})
                    AND NOT EXISTS (SELECT FROM {schema}.person_member m JOIN core.person_mention p ON p.id = m.mention_id
                        WHERE m.person_id = s.entity_id AND {Plain("s.text")} IN
                            ({Plain("p.raw_name")}, {Plain("concat(p.given_names, ' ', p.family_name)")}, {Plain("concat(p.given_names, ' ', p.usage_name)")}));
                DELETE FROM {schema}.person_redirect WHERE person_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.org_redirect WHERE org_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.person_member WHERE person_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.person WHERE id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.org_member WHERE org_id IN (SELECT id FROM emptied);
                DELETE FROM {schema}.org WHERE id IN (SELECT id FROM emptied);
                DROP TABLE emptied, unproven;
                """);
        // Un passage tient à deux fonctions, à leurs organismes et à leurs secteurs : il est relu plutôt que deviné.
        await ExecuteAsync($"DELETE FROM {schema}.passage; {Moves.Write(schema)}");
        await ExecuteAsync("DROP TABLE touched");
        return removed;

        // Deux écritures qui ne diffèrent que par la casse ou les accents partagent une entrée.
        static string Plain(string text) => $"regexp_replace(lower(public.unaccent({text})), '[^a-z0-9]+', '', 'g')";

        Task<int> ExecuteAsync(string sql) => db.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, commandTimeout: 0, cancellationToken: token));
    }
}
