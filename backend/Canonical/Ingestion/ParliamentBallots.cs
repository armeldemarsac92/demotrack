using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal static class ParliamentBallots
{
    internal static async Task<SnapshotResult> ImportAsync(SnapshotStore store, string source,
        IAsyncEnumerable<ParliamentaryBallot> stream, CancellationToken token)
    {
        var (chamber, url) = SourceArchive(source);
        await using var cursor = stream.GetAsyncEnumerator(token);
        if (!await cursor.MoveNextAsync())
            throw new InvalidDataException("Aucun scrutin n’a été lu.");

        var first = cursor.Current;
        var file = first.Document;
        if (file.Id != $"{chamber}:{file.Sha256}" || file.Url != url || first.PositionsWithoutBallot < 0 ||
            !DateTimeOffset.TryParse(first.VersionUpdatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var updated))
            throw new InvalidDataException("L’archive de scrutins ou sa date de modification est invalide.");

        var edition = updated.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var document = new ObservationDocument($"archive:{source}", $"{file.Filename}:{edition}",
            file.Producer, file.Title, file.Url, file.License, DateTimeOffset.Parse(file.CollectedAt, CultureInfo.InvariantCulture),
            null, file.Sha256, updated);
        return await store.AcceptAsync(new ObservationSnapshot(source, document, [],
            first.PositionsWithoutBallot, first.PositionsWithoutBallot,
            new Dictionary<string, int> { ["ballot"] = 1_000, ["vote"] = 100_000 }), token, cursor);
    }

    private static (string Chamber, string Url) SourceArchive(string source) => source switch
    {
        AssembleeVotes.Source => (AssembleeConnector.Source, AssembleeConnector.VotesUrl),
        SenatVotes.Source => (SenatConnector.Source, SenatConnector.VotesUrl),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Source de scrutins inconnue.")
    };

    // Only the current group stays in memory. All groups share the acceptance transaction.
    internal static async Task<(int Ballots, int Votes, int Saved)> WriteAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid batchId, string source, IAsyncEnumerator<ParliamentaryBallot> cursor,
        CancellationToken token)
    {
        var (chamber, _) = SourceArchive(source);
        var excluded = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT external_id FROM ingestion.withdrawal WHERE source = @source AND scope = 'observation'
            """, new { source }, transaction, cancellationToken: token))).ToHashSet(StringComparer.Ordinal);
        var first = cursor.Current;
        var ballots = 0;
        var votes = 0;
        var saved = 0;
        var group = new List<ParliamentaryBallot>(128);
        var more = true;
        while (more)
        {
            group.Clear();
            do
            {
                var row = cursor.Current;
                if (row.Document != first.Document || row.VersionUpdatedAt != first.VersionUpdatedAt ||
                    row.PositionsWithoutBallot != first.PositionsWithoutBallot)
                    throw new InvalidDataException("Le flux de scrutins mélange plusieurs archives.");
                group.Add(row);
                ballots++;
                votes += row.Votes.Count;
                more = await cursor.MoveNextAsync();
            } while (more && group.Count < group.Capacity);

            var rows = JsonSerializer.Serialize(group.Select(row => new
            {
                id = row.ExternalId,
                number = row.Number,
                title = row.Title,
                held = row.Date,
                result = row.Result,
                locator = row.Locator
            }));
            var ids = (await connection.QueryAsync<(string Key, long Id)>(new CommandDefinition("""
                WITH ballots AS (
                    SELECT * FROM jsonb_to_recordset(@rows::jsonb) AS b(id text, number text, title text, held date, result text, locator text)
                ), inserted AS (
                    INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind, locator,
                        assertion_kind, visibility, document_references)
                    SELECT @batchId, id, id, 'ballot', locator, 'official_record', 'public', '{}'
                    FROM ballots WHERE NOT EXISTS (
                        SELECT FROM ingestion.withdrawal AS w WHERE w.source = @source AND w.external_id = ballots.id)
                    RETURNING id, external_id
                ), details AS (
                    INSERT INTO ingestion.parliament_ballot_observation (observation_id, batch_id, ballot_number, title, held_on, result)
                    SELECT inserted.id, @batchId, number, title, held, result
                    FROM inserted JOIN ballots ON ballots.id = inserted.external_id
                )
                SELECT external_id, id FROM inserted
                """, new { batchId, source, rows }, transaction, cancellationToken: token))).ToDictionary(r => r.Key, r => r.Id);
            saved += ids.Count;
            await using var copy = await connection.BeginBinaryImportAsync("""
                COPY ingestion.parliament_vote_observation
                    (batch_id, ballot_id, actor_key, external_id, position, mandate_id, by_delegation, delegator_key,
                     source_status, reason_code, locator) FROM STDIN (FORMAT BINARY)
                """, token);
            foreach (var ballot in group)
            {
                if (!ids.TryGetValue(ballot.ExternalId, out var ballotId))
                    continue;
                foreach (var vote in ballot.Votes)
                {
                    var key = $"vote:{ballot.ExternalId}:{vote.ActorId}";
                    if (excluded.Contains(key))
                        continue;
                    await copy.StartRowAsync(token);
                    await copy.WriteAsync(batchId, NpgsqlDbType.Uuid, token);
                    await copy.WriteAsync(ballotId, NpgsqlDbType.Bigint, token);
                    await copy.WriteAsync($"{chamber}:person:{vote.ActorId}", NpgsqlDbType.Text, token);
                    await copy.WriteAsync(key, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(vote.Position, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(vote.MandateId, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(vote.ByDelegation, NpgsqlDbType.Boolean, token);
                    var delegatorKey = vote.DelegatorId is { } delegator ? $"{chamber}:person:{delegator}" : null;
                    await copy.WriteAsync(delegatorKey, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(vote.SourceStatus, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(vote.PositionReasonCode, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(vote.Locator, NpgsqlDbType.Text, token);
                }
            }
            saved += checked((int)await copy.CompleteAsync(token));
        }
        return (ballots, votes, saved);
    }
}
