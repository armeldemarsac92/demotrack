using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record PositionTypeOption(string Code, string Label);

internal static class PositionTypeCatalog
{
    internal static bool IsAdmissible(string label) => !string.IsNullOrWhiteSpace(label) && !label.Any(char.IsControl) &&
        Encoding.UTF8.GetByteCount(label) <= 1024 && ObservationNames.Normalize(label).Length > 0;

    internal static Task<bool> MatchesAdmittedTypeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        PositionObservation position, string code, string label, CancellationToken token)
    {
        if (position.PositionTypeLabel is not { } proposed)
            return Task.FromResult(position.PositionKind == code);
        // The surviving, generic evidence cannot vouch for a later classification.
        if (code == "documented_position" || !IsAdmissible(proposed))
            return Task.FromResult(false);
        return connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT COALESCE(ingestion.position_type_label_key(@proposed) = ingestion.position_type_label_key(@label), false)
            """, new { proposed, label }, transaction, cancellationToken: token));
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ResolveAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IEnumerable<PositionObservation> positions, CancellationToken token)
    {
        var proposals = positions.Where(p => p.PositionTypeLabel is { } label && IsAdmissible(label)).ToArray();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (proposals.Length == 0)
            return result;

        var labels = proposals.Select(p => p.PositionTypeLabel!).Distinct(StringComparer.Ordinal).ToArray();
        var choices = (await connection.QueryAsync<(string Label, string Key, string? Code, string? Origin)>(new CommandDefinition("""
            SELECT proposal.label, proposal.key, known.code, known.origin
            FROM (SELECT label, ingestion.position_type_label_key(label) AS key FROM unnest(@labels) label) proposal
            LEFT JOIN ingestion.available_position_type known ON known.normalized_label = proposal.key
            WHERE proposal.key IS NOT NULL
            """, new { labels }, transaction, cancellationToken: token))).ToLookup(row => row.Label, StringComparer.Ordinal);

        foreach (var position in proposals)
        {
            var candidates = choices[position.PositionTypeLabel!].ToArray();
            if (candidates.Length == 0)
                continue;

            // Prefer a supported code supplied by the reading, then the controlled
            // vocabulary. Never infer equivalence from similar wording.
            var known = candidates.FirstOrDefault(c => c.Code == position.PositionKind && c.Code != "documented_position");
            var code = known.Code ?? candidates.FirstOrDefault(c => c.Origin == "known").Code;
            var observed = candidates.Where(c => c.Origin == "observed").ToArray();
            if (code is null && observed is [var single])
                code = single.Code;
            result[position.Evidence.ExternalId] = code ?? "openai_" + DocumentExtraction.Digest(candidates[0].Key);
        }
        return result;
    }

    internal static async Task<IReadOnlyList<PositionTypeOption>> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, CancellationToken token)
    {
        var types = await connection.QueryAsync<PositionTypeOption>(new CommandDefinition("""
            SELECT code, label FROM ingestion.available_position_type ORDER BY code COLLATE "C"
            """, transaction: transaction, cancellationToken: token));
        return types.AsList();
    }
}
