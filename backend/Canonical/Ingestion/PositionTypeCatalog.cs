using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record PositionTypeOption(string Code, string Label);

internal sealed class PositionTypeCatalog(NpgsqlDataSource dataSource)
{
    public async Task<IReadOnlyList<PositionTypeOption>> ReadAsync(CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await ReadAsync(connection, null, token);
    }

    public static async Task<IReadOnlyList<PositionTypeOption>> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, CancellationToken token)
    {
        var options = await connection.QueryAsync<PositionTypeOption>(new CommandDefinition("""
            SELECT code AS Code, label AS Label
            FROM ingestion.position_type
            ORDER BY code COLLATE "C"
            """, transaction: transaction, cancellationToken: token));
        return options.AsList();
    }

    public static async Task ResolveStagedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PositionObservation[] positions, CancellationToken token)
    {
        const string stage = """
            CREATE TEMP TABLE proposed_position_type ON COMMIT DROP AS
            SELECT stage.external_id, btrim(proposed.label) AS label,
                   ingestion.position_type_label_key(proposed.label) AS key
            FROM observation_stage AS stage
            JOIN unnest(@keys, @labels) AS proposed(external_id, label) USING (external_id)
            WHERE NOT stage.suppressed;
            DELETE FROM proposed_position_type WHERE key IS NULL;
            SELECT ingestion.lock_proposed_position_types() WHERE EXISTS (SELECT FROM proposed_position_type);
            """;
        await connection.ExecuteAsync(new CommandDefinition(stage, new
        {
            keys = positions.Select(position => position.Evidence.ExternalId).ToArray(),
            labels = positions.Select(position => position.PositionTypeLabel!).ToArray()
        }, transaction, cancellationToken: token));

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.position_type (code, label, normalized_label, origin)
            SELECT 'openai_' || encode(sha256(convert_to(key, 'UTF8')), 'hex'), min(label COLLATE "C"), key, 'openai'
            FROM proposed_position_type GROUP BY key
            ON CONFLICT DO NOTHING
            """, transaction: transaction, cancellationToken: token));
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE observation_stage AS stage SET business_kind = type.code
            FROM proposed_position_type AS proposed
            JOIN ingestion.position_type AS type ON type.normalized_label = proposed.key
            WHERE stage.external_id = proposed.external_id
            """, transaction: transaction, cancellationToken: token));
    }
}
