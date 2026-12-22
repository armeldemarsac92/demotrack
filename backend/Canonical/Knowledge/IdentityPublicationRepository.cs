using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal readonly record struct PublicationLink(Guid Alias, Guid Root, string Method);
internal readonly record struct PublicationAnchor(Guid Alias, Guid? Root, bool CanFormCycle);

// Restored databases maintain a lookup table. A clean schema reads the
// evidence directly, so it has neither the catalogue nor the lookup table.
internal sealed class IdentityPublicationRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private CommandDefinition Command(string sql, object? values = null) =>
        new(sql, values, tx, cancellationToken: token);

    internal Task<IEnumerable<long>> MandatesAsync(Guid[] batches) =>
        db.QueryAsync<long>(Command("""
            SELECT observation_id FROM ingestion.position_observation
            WHERE to_regclass('knowledge.identity_publication_link') IS NOT NULL
              AND batch_id = ANY(@batches) AND position_kind = 'elected_mandate'
            """, new { batches }));

    internal async Task<Guid[]> AliasesAsync(string method, long[] affected) =>
        (await db.QueryAsync<Guid>(Command("""
            SELECT DISTINCT member.id FROM knowledge.identity_candidate d
            CROSS JOIN LATERAL (
                SELECT d.subject_id AS id
                UNION ALL SELECT d.claimant_id WHERE d.method = @legalUnit
            ) member
            WHERE to_regclass('knowledge.identity_publication_link') IS NOT NULL
              AND method = @method AND rule_version = 1
              AND (decision_observation_id = ANY(@affected) OR claim_observation_id = ANY(@affected))
            """, new { method, affected, legalUnit = RegisterIdentities.LegalUnit }))).ToArray();

    internal async Task<HashSet<PublicationLink>> SupportedAsync(Guid[] aliases)
    {
        await db.ExecuteAsync(Command("SELECT pg_advisory_xact_lock(hashtextextended('demotrack.identity_publication', 0))"));
        var result = (await db.QueryAsync<PublicationLink>(Command("""
            SELECT d.subject_id AS Alias, d.claimant_id AS Root, d.method
            FROM knowledge.identity_candidate d
            JOIN knowledge.identity_publication_proof_adapter a
              ON (a.method, a.direct_rule_version) = (d.method, d.rule_version)
            WHERE d.state = 'confirmed' AND d.subject_id = ANY(@aliases)
            """, new { aliases }))).ToHashSet();

        // Additional members may be supported by several observations. The
        // installed catalogue holds regclass identifiers, never source input.
        var views = await db.QueryAsync<(string Method, string? Relation)>(Command("""
            SELECT a.method, quote_ident(n.nspname) || '.' || quote_ident(c.relname)
            FROM knowledge.identity_publication_proof_adapter a
            LEFT JOIN pg_catalog.pg_class c ON c.oid = a.members_view
            LEFT JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE a.members_view IS NOT NULL
            """));
        foreach (var (method, relation) in views)
        {
            if (relation is null)
                throw new InvalidOperationException("Une vue de justificatifs de publication est introuvable.");
            result.UnionWith(await db.QueryAsync<PublicationLink>(Command(
                $"SELECT alias_id AS Alias, canonical_id AS Root, @method::text AS Method FROM {relation} WHERE alias_id = ANY(@aliases)",
                new { aliases, method })));
        }
        return result;
    }

    internal async Task<HashSet<PublicationLink>> ComponentAsync(Guid[] ids) =>
        (await db.QueryAsync<PublicationLink>(Command("""
            WITH RECURSIVE connected(id) AS (
                SELECT unnest(@ids)
                UNION
                SELECT neighbor.id FROM connected node
                CROSS JOIN LATERAL (
                    SELECT canonical_id AS id FROM knowledge.identity_publication_link WHERE alias_id = node.id
                    UNION ALL
                    SELECT alias_id FROM knowledge.identity_publication_link WHERE canonical_id = node.id
                ) neighbor
            )
            SELECT alias_id AS Alias, canonical_id AS Root, method
            FROM knowledge.identity_publication_link JOIN connected ON id = alias_id
            """, new { ids }))).ToHashSet();

    internal Task UpdateCycleFlagsAsync(Guid[] neighbors, Guid[] cyclic) =>
        db.ExecuteAsync(Command("""
            UPDATE knowledge.identity_publication_anchor SET can_form_cycle = (alias_id = ANY(@cyclic))
            WHERE alias_id = ANY(@neighbors) AND can_form_cycle IS DISTINCT FROM (alias_id = ANY(@cyclic))
            """, new { neighbors, cyclic }));

    internal async Task ApplyAsync(PublicationLink[] removed, PublicationLink[] added, Guid[] orphaned,
        PublicationAnchor[] anchors)
    {
        static object Rows(PublicationLink[] links) => new
        {
            aliases = links.Select(r => r.Alias).ToArray(),
            roots = links.Select(r => r.Root).ToArray(),
            methods = links.Select(r => r.Method).ToArray()
        };

        if (removed.Length > 0)
            await db.ExecuteAsync(Command("""
                DELETE FROM knowledge.identity_publication_link edge
                USING unnest(@aliases, @roots, @methods) AS old(alias_id, canonical_id, method)
                WHERE (edge.alias_id, edge.canonical_id, edge.method) = (old.alias_id, old.canonical_id, old.method)
                """, Rows(removed)));
        if (added.Length > 0)
            await db.ExecuteAsync(Command("""
                INSERT INTO knowledge.identity_publication_link (alias_id, canonical_id, method)
                SELECT * FROM unnest(@aliases, @roots, @methods)
                """, Rows(added)));
        if (orphaned.Length > 0)
            await db.ExecuteAsync(Command("DELETE FROM knowledge.identity_publication_anchor WHERE alias_id = ANY(@orphaned)",
                new { orphaned }));
        if (anchors.Length > 0)
            await db.ExecuteAsync(Command("""
                INSERT INTO knowledge.identity_publication_anchor AS current (alias_id, canonical_id, can_form_cycle)
                SELECT * FROM unnest(@aliases, @roots, @cycles)
                ON CONFLICT (alias_id) DO UPDATE SET canonical_id = EXCLUDED.canonical_id, can_form_cycle = EXCLUDED.can_form_cycle
                WHERE (current.canonical_id, current.can_form_cycle) IS DISTINCT FROM (EXCLUDED.canonical_id, EXCLUDED.can_form_cycle)
                """, new
            {
                aliases = anchors.Select(a => a.Alias).ToArray(),
                roots = anchors.Select(a => a.Root).ToArray(),
                cycles = anchors.Select(a => a.CanFormCycle).ToArray()
            }));
    }
}
