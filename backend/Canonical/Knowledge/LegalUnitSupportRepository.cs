using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Keep the exact reasons to publish a selected register entry. A profile
// read can then verify the attached receipts without expanding every
// contribution in the database, including those unrelated to the profile.
internal sealed class LegalUnitSupportRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task RefreshAsync(string[]? numbers = null)
    {
        if (numbers is { Length: 0 })
            return;

        await db.ExecuteAsync(new CommandDefinition(IdentityOperations.ResolutionLock, transaction: tx, cancellationToken: token));
        var selected = (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT siren FROM knowledge.legal_unit_selection
            WHERE @numbers::text[] IS NULL OR siren = ANY(@numbers)
            """, new { numbers }, tx, cancellationToken: token))).ToArray();
        if (selected.Length == 0)
            return;

        await db.ExecuteAsync(new CommandDefinition("""
            WITH current_support AS MATERIALIZED (
                SELECT DISTINCT requested.siren, support.batch_id, support.document_id, support.observation_id
                FROM unnest(@selected::text[]) requested(siren)
                CROSS JOIN LATERAL (
                    SELECT batch_id, document_id, observation_id FROM knowledge.directory_contribution
                    WHERE siren = requested.siren AND can_publish
                      AND registry_identifiers @> ARRAY['siren:' || requested.siren] OFFSET 0
                ) support
            ), obsolete AS (
                DELETE FROM knowledge.legal_unit_support prior WHERE prior.siren = ANY(@selected)
                  AND NOT EXISTS (
                      SELECT FROM current_support item
                      WHERE (item.siren, item.batch_id, item.document_id, item.observation_id) =
                            (prior.siren, prior.batch_id, prior.document_id, prior.observation_id))
            )
            INSERT INTO knowledge.legal_unit_support (siren, batch_id, document_id, observation_id)
            SELECT * FROM current_support ON CONFLICT DO NOTHING
            """, new { selected }, tx, cancellationToken: token));
    }
}
