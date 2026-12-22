using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed class CorporateMandateWithdrawalKeys(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    // Historical withdrawal channels include the declaration, its notice
    // readings and the former name of the BODACC enrichment source.
    internal static bool ExpandsNoticeKeys(string source) => source is "bodacc" or "hatvp-bodacc";
    internal static bool AffectsMandates(WithdrawalKey key) => key.Source == "hatvp" || ExpandsNoticeKeys(key.Source);

    internal async Task<bool> ExpandAsync(WithdrawalKey[] removals)
    {
        var keys = removals.Where(row => ExpandsNoticeKeys(row.Source))
            .Select(row => row.Key).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0)
            return false;

        // A withdrawal of any known edition of a notice also addresses every
        // excerpt of that notice. Retain the canonical document revocation.
        var notices = (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT DISTINCT d.external_id FROM ingestion.document d
            JOIN unnest(@keys::text[]) withdrawn(key) ON withdrawn.key IN (d.version, d.sha256, 'bodacc:' || d.external_id)
                OR withdrawn.key = ANY(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url))
            WHERE d.source = 'bodacc' AND d.external_id ~ '^[ABC][0-9]+$'
            """, new { keys }, tx, cancellationToken: token))).ToArray();
        if (notices.Length == 0)
            return false;

        return await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.withdrawal (source, scope, external_id)
            SELECT 'bodacc', 'document', key FROM unnest(@notices::text[]) key
            ORDER BY key
            ON CONFLICT DO NOTHING
            """, new { notices }, tx, cancellationToken: token)) != 0;
    }
}
