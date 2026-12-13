using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Messaging;

internal static class PostgreSqlOutbox
{
    public static async Task RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ObservationBatchAccepted message, CancellationToken cancellationToken)
    {
        if (message != ObservationBatchAccepted.Create(message.ImportId, message.Source, message.Revision))
            throw new ArgumentException("The message ID and version must match the import event.", nameof(message));

        var parameters = new
        {
            ObservationBatchAccepted.EventType,
            message.EventId,
            message.ImportId,
            message.Source,
            message.Revision,
            message.ContractVersion
        };
        var inserted = await connection.ExecuteAsync(new CommandDefinition("""
            WITH recorded AS (
                INSERT INTO events.event_journal (event_id, event_type, import_id, source, revision, contract_version)
                VALUES (@EventId, @EventType, @ImportId, @Source, @Revision, @ContractVersion)
                ON CONFLICT (event_id) DO NOTHING
                RETURNING event_id
            )
            INSERT INTO events.outbox (event_id)
            SELECT event_id FROM recorded
            """, parameters, transaction, cancellationToken: cancellationToken));

        if (inserted == 0 && !await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM events.event_journal
                WHERE event_id = @EventId AND event_type = @EventType AND import_id = @ImportId
                    AND source = @Source AND revision = @Revision AND contract_version = @ContractVersion
            )
            """, parameters, transaction, cancellationToken: cancellationToken)))
        {
            throw new InvalidOperationException($"Event {message.EventId} already exists with different data.");
        }
    }
}
