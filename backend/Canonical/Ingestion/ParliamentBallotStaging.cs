using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal static class ParliamentBallotStaging
{
    private const int BallotsPerWrite = 128;

    public static async Task<(int Ballots, int Votes)> CopyAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IAsyncEnumerator<CollectedBallot> editions, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(Create, transaction: transaction, cancellationToken: token));
        await using var import = await connection.BeginBinaryImportAsync(
            """
            COPY parliament_stage (ordinal, external_id, locator, actor_key, ballot_number, title, held_on,
                result, position, mandate_id, by_delegation, delegator_key, source_status, reason_code)
            FROM STDIN (FORMAT BINARY)
            """, token);
        var ballots = 0;
        var votes = 0;
        do
        {
            var ballot = editions.Current.Ballot;
            ballots++;
            await StartRowAsync(ballot.Evidence, ballots, null);
            await TextAsync(ballot.Number);
            await TextAsync(ballot.Title);
            if (ballot.HeldOn is { } heldOn)
                await import.WriteAsync(heldOn, NpgsqlDbType.Date, token);
            else
                await import.WriteNullAsync(token);
            await TextAsync(ballot.Result);
            for (var field = 0; field < 6; field++)
                await import.WriteNullAsync(token);

            foreach (var vote in ballot.Votes)
            {
                await StartRowAsync(vote.Evidence, ballots, vote.ActorKey);
                for (var field = 0; field < 4; field++)
                    await import.WriteNullAsync(token);
                await TextAsync(vote.Position);
                await TextAsync(vote.MandateId);
                if (vote.ByDelegation is { } delegated)
                    await import.WriteAsync(delegated, NpgsqlDbType.Boolean, token);
                else
                    await import.WriteNullAsync(token);
                await TextAsync(vote.DelegatorKey);
                await TextAsync(vote.SourceStatus);
                await TextAsync(vote.ReasonCode);
                votes++;
            }
        } while (await editions.MoveNextAsync());

        await import.CompleteAsync(token);
        return (ballots, votes);

        async Task StartRowAsync(ObservationEvidence evidence, int ordinal, string? actorKey)
        {
            await import.StartRowAsync(token);
            await import.WriteAsync(ordinal, NpgsqlDbType.Integer, token);
            await TextAsync(evidence.ExternalId);
            await TextAsync(evidence.Locator);
            await TextAsync(actorKey);
        }

        Task TextAsync(string? value) => value is null
            ? import.WriteNullAsync(token)
            : import.WriteAsync(value, NpgsqlDbType.Text, token);
    }

    public static async Task<int> PersistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid batchId, string source, int ballots, CancellationToken token)
    {
        var saved = await connection.QuerySingleAsync<int>(new CommandDefinition(PersistBallots, new { batchId, source },
            transaction, cancellationToken: token));
        for (var first = 1; first <= ballots; first += BallotsPerWrite)
        {
            saved += await connection.ExecuteAsync(new CommandDefinition(PersistVotes,
                new { batchId, source, first, end = first + BallotsPerWrite }, transaction, cancellationToken: token));
        }
        return saved;
    }

    private const string Create = """
        CREATE TEMP TABLE parliament_stage (
            ordinal integer NOT NULL,
            external_id text NOT NULL,
            locator text NOT NULL,
            actor_key text,
            ballot_number text,
            title text,
            held_on date,
            result text,
            position text,
            mandate_id text,
            by_delegation boolean,
            delegator_key text,
            source_status text,
            reason_code text
        ) ON COMMIT DROP
        """;

    private const string PersistBallots = """
        CREATE INDEX ON parliament_stage (ordinal) WHERE actor_key IS NOT NULL;
        ANALYZE parliament_stage;
        CREATE TEMP TABLE parliament_ballot_stage ON COMMIT DROP AS
        SELECT stage.ordinal, nextval('ingestion.observation_id_seq'::regclass) AS id,
               stage.external_id, stage.locator, stage.ballot_number, stage.title, stage.held_on, stage.result
        FROM parliament_stage AS stage
        WHERE stage.actor_key IS NULL AND NOT EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE withdrawal.source = @source AND withdrawal.external_id = stage.external_id
        );
        CREATE UNIQUE INDEX ON parliament_ballot_stage (ordinal);
        ANALYZE parliament_ballot_stage;

        INSERT INTO ingestion.observation (id, batch_id, external_id, source_record_id, kind, locator,
            assertion_kind, visibility, document_references) OVERRIDING SYSTEM VALUE
        SELECT id, @batchId, external_id, external_id, 'ballot', locator, 'official_record', 'public', '{}'
        FROM parliament_ballot_stage;

        INSERT INTO ingestion.parliament_ballot_observation (observation_id, batch_id, ballot_number, title, held_on, result)
        SELECT id, @batchId, ballot_number, title, held_on, result FROM parliament_ballot_stage;

        SELECT count(*)::integer FROM parliament_ballot_stage
        """;

    private const string PersistVotes = """
        INSERT INTO ingestion.parliament_vote_observation
            (batch_id, ballot_id, actor_key, external_id, position, mandate_id, by_delegation, delegator_key,
             source_status, reason_code, locator)
        SELECT @batchId, ballot.id, stage.actor_key, stage.external_id, stage.position, stage.mandate_id,
               stage.by_delegation, stage.delegator_key, stage.source_status, stage.reason_code, stage.locator
        FROM parliament_stage AS stage
        JOIN parliament_ballot_stage AS ballot USING (ordinal)
        WHERE stage.actor_key IS NOT NULL AND stage.ordinal >= @first AND stage.ordinal < @end
          AND NOT EXISTS (
              SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = @source
                AND withdrawal.scope = 'observation' AND withdrawal.external_id = stage.external_id
          )
        """;
}
