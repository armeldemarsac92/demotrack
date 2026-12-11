using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record PositionTypeOption(string Code, string Label);

internal sealed class PositionTypeCatalog(NpgsqlDataSource dataSource)
{
    public async Task<IReadOnlyList<PositionTypeOption>> ReadAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var options = await connection.QueryAsync<PositionTypeOption>(new CommandDefinition("""
            SELECT code AS Code, label AS Label
            FROM ingestion.position_type
            ORDER BY code COLLATE "C"
            """, cancellationToken: token));
        return options.AsList();
    }

    public static async Task<string> ResolveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string proposedLabel, CancellationToken token)
    {
        var label = proposedLabel.Trim();
        var normalizedLabel = ObservationNames.Normalize(label);
        var code = "openai_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedLabel)));
        var inserted = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            INSERT INTO ingestion.position_type (code, label, normalized_label, origin)
            VALUES (@code, @label, @normalizedLabel, 'openai')
            ON CONFLICT DO NOTHING
            RETURNING code
            """, new { code, label, normalizedLabel }, transaction, cancellationToken: token));
        // A separate statement can see the row committed by a concurrent insert.
        return inserted ?? await connection.QuerySingleAsync<string>(new CommandDefinition("""
            SELECT code FROM ingestion.position_type WHERE normalized_label = @normalizedLabel
            """, new { normalizedLabel }, transaction, cancellationToken: token));
    }
}
