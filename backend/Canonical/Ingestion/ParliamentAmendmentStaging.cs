using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal sealed record AmendmentCounts(int Amendments, int Authors);

internal static class ParliamentAmendmentStaging
{
    private const int AmendmentsPerWrite = 2_000;

    public static async Task<AmendmentCounts> CopyAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IAsyncEnumerator<CollectedAmendment> amendments, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(Create, transaction: transaction, cancellationToken: token));
        await using var import = await connection.BeginBinaryImportAsync(
            """
            COPY parliament_amendment_stage (ordinal, external_id, provider_id, provider_ids, text_key, amendment_number,
                filed_on, result, record_url, locator, actor_keys, author_roles, author_locators, author_ranks)
            FROM STDIN (FORMAT BINARY)
            """, token);
        var document = amendments.Current.Document;
        var amendmentCount = 0;
        var authorCount = 0;
        do
        {
            var amendment = amendments.Current;
            if (amendment.Document != document || amendment.FiledOn is not { } filedOn)
            {
                throw new InvalidDataException("L’amendement doit appartenir à l’archive en cours et avoir une date de dépôt.");
            }

            await import.StartRowAsync(token);
            await import.WriteAsync(++amendmentCount, NpgsqlDbType.Integer, token);
            await WriteTextAsync(amendment.AmendmentKey);
            await WriteTextAsync(amendment.ProviderId);
            const NpgsqlDbType textArray = NpgsqlDbType.Array | NpgsqlDbType.Text;
            await import.WriteAsync(amendment.ProviderIds.ToArray(), textArray, token);
            await WriteTextAsync(amendment.TextId);
            await WriteTextAsync(amendment.Number);
            await import.WriteAsync(filedOn, NpgsqlDbType.Date, token);
            await WriteTextAsync(amendment.Status);
            await WriteTextAsync(amendment.RecordUrl);
            await WriteTextAsync(amendment.Locator);

            var actorKeys = new string[amendment.Authors.Count];
            var roles = new string[actorKeys.Length];
            var locators = new string[actorKeys.Length];
            var ranks = new int?[actorKeys.Length];
            for (var index = 0; index < actorKeys.Length; index++)
            {
                var author = amendment.Authors[index];
                actorKeys[index] = author.ActorKey;
                roles[index] = author.Role;
                locators[index] = author.Locator;
                ranks[index] = author.ProviderRank;
            }
            await import.WriteAsync(actorKeys, textArray, token);
            await import.WriteAsync(roles, textArray, token);
            await import.WriteAsync(locators, textArray, token);
            await import.WriteAsync(ranks, NpgsqlDbType.Array | NpgsqlDbType.Integer, token);
            authorCount += actorKeys.Length;
        } while (await amendments.MoveNextAsync());

        await import.CompleteAsync(token);
        return new AmendmentCounts(amendmentCount, authorCount);

        Task WriteTextAsync(string? value) => value is null
            ? import.WriteNullAsync(token)
            : import.WriteAsync(value, NpgsqlDbType.Text, token);
    }

    public static async Task<int> PersistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        CancellationToken token)
    {
        var conflictingProviderKey = await connection.QuerySingleAsync<bool>(new CommandDefinition(PersistProviderKeys,
            new { batchId }, transaction, cancellationToken: token));
        if (conflictingProviderKey)
        {
            throw new InvalidDataException("Un identifiant d’amendement officiel désigne plusieurs amendements dans la source.");
        }
        await connection.ExecuteAsync(new CommandDefinition(ResolveWithdrawals, new { batchId }, transaction,
            cancellationToken: token));
        var last = await connection.QuerySingleAsync<int>(new CommandDefinition(
            "SELECT coalesce(max(ordinal), 0) FROM parliament_amendment_stage", transaction: transaction,
            cancellationToken: token));
        var saved = 0;
        for (var first = 1; first <= last; first += AmendmentsPerWrite)
        {
            var range = new { batchId, first, end = first + AmendmentsPerWrite };
            saved += await connection.QuerySingleAsync<int>(new CommandDefinition(PersistAmendments, range, transaction,
                cancellationToken: token));
            saved += await connection.ExecuteAsync(new CommandDefinition(PersistAuthors, range, transaction,
                cancellationToken: token));
        }
        return saved;
    }

    private const string Create = """
        CREATE TEMP TABLE parliament_amendment_stage (
            ordinal integer PRIMARY KEY,
            observation_id bigint NOT NULL DEFAULT nextval('ingestion.observation_id_seq'::regclass),
            external_id text NOT NULL,
            provider_id text NOT NULL,
            provider_ids text[] NOT NULL,
            text_key text NOT NULL,
            amendment_number text NOT NULL,
            filed_on date NOT NULL,
            result text,
            record_url text NOT NULL,
            locator text NOT NULL,
            actor_keys text[] NOT NULL,
            author_roles text[] NOT NULL,
            author_locators text[] NOT NULL,
            author_ranks integer[] NOT NULL
        ) ON COMMIT DROP
        """;

    private const string PersistProviderKeys = """
        INSERT INTO ingestion.parliament_amendment_provider_key (source, provider_id, amendment_key)
        SELECT batch.source, official.provider_id, stage.external_id
        FROM ingestion.batch AS batch
        CROSS JOIN parliament_amendment_stage AS stage
        CROSS JOIN LATERAL unnest(stage.provider_ids) AS official(provider_id)
        WHERE batch.id = @batchId
        ON CONFLICT (source, provider_id) DO NOTHING;

        SELECT EXISTS (
            SELECT FROM ingestion.batch AS batch
            CROSS JOIN parliament_amendment_stage AS stage
            CROSS JOIN LATERAL unnest(stage.provider_ids) AS official(provider_id)
            CROSS JOIN LATERAL (
                SELECT amendment_key
                FROM ingestion.parliament_amendment_provider_key
                WHERE source = batch.source AND provider_id = official.provider_id
                LIMIT 1
            ) AS mapping
            WHERE batch.id = @batchId AND mapping.amendment_key <> stage.external_id
        )
        """;

    private const string ResolveWithdrawals = """
        INSERT INTO ingestion.withdrawal (source, scope, external_id, recorded_at)
        SELECT batch.source, 'observation', mapping.amendment_key, min(withdrawal.recorded_at)
        FROM ingestion.batch AS batch
        JOIN ingestion.withdrawal AS withdrawal ON withdrawal.source = batch.source
        JOIN ingestion.parliament_amendment_provider_key AS mapping
          ON (mapping.source, mapping.provider_id) = (withdrawal.source, withdrawal.external_id)
        WHERE batch.id = @batchId AND mapping.amendment_key <> mapping.provider_id
        GROUP BY batch.source, mapping.amendment_key
        ON CONFLICT DO NOTHING
        """;

    private const string PersistAmendments = """
        DELETE FROM parliament_amendment_stage AS stage
        USING ingestion.batch AS batch
        WHERE stage.ordinal >= @first AND stage.ordinal < @end AND batch.id = @batchId AND EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE withdrawal.source = batch.source AND withdrawal.external_id IN (stage.external_id, stage.provider_id)
        );

        INSERT INTO ingestion.observation (id, batch_id, external_id, source_record_id, kind, locator,
            assertion_kind, visibility, document_references) OVERRIDING SYSTEM VALUE
        SELECT observation_id, @batchId, external_id, provider_id, 'amendment', locator, 'official_record', 'public', '{}'
        FROM parliament_amendment_stage WHERE ordinal >= @first AND ordinal < @end;

        INSERT INTO ingestion.parliament_amendment_observation (
            observation_id, batch_id, provider_id, text_key, amendment_number, filed_on, result, record_url)
        SELECT observation_id, @batchId, provider_id, text_key, amendment_number, filed_on, result, record_url
        FROM parliament_amendment_stage WHERE ordinal >= @first AND ordinal < @end;

        SELECT count(*)::integer FROM parliament_amendment_stage WHERE ordinal >= @first AND ordinal < @end
        """;

    private const string PersistAuthors = """
        INSERT INTO ingestion.parliament_amendment_author (batch_id, amendment_id, actor_key, external_id, role, locator, provider_rank)
        SELECT @batchId, stage.observation_id, author.actor_key, proof.external_id, author.role, author.locator, author.provider_rank
        FROM ingestion.batch AS batch
        CROSS JOIN parliament_amendment_stage AS stage
        CROSS JOIN LATERAL unnest(stage.actor_keys, stage.author_roles, stage.author_locators, stage.author_ranks)
          AS author(actor_key, role, locator, provider_rank)
        CROSS JOIN LATERAL (VALUES ('amendment-author:' || stage.external_id || ':' || author.actor_key)) AS proof(external_id)
        WHERE stage.ordinal >= @first AND stage.ordinal < @end AND batch.id = @batchId AND NOT EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal
            WHERE withdrawal.source = batch.source AND withdrawal.scope = 'observation'
                AND withdrawal.external_id = proof.external_id
        )
        """;
}
