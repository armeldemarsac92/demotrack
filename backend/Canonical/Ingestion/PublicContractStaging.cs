using System.Text.Json;
using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal static class PublicContractStaging
{
    private const int ContractsPerWrite = 2_000;
    private static readonly JsonSerializerOptions NestedRows = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static async Task<(int Occurrences, int Contracts)> CopyAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, IAsyncEnumerator<CollectedPublicContract> records, CancellationToken token)
    {
        await connection.ExecuteAsync(new CommandDefinition(Create, transaction: transaction, cancellationToken: token));
        var occurrences = 0;
        await using (var import = await connection.BeginBinaryImportAsync(
            """
            COPY public_contract_stage (
                ordinal, external_id, contract_key, version_key, market_id, locator, buyer_siret, buyer_identifier_valid,
                provider, nature, subject, cpv, procedure, notification_date, publication_date, amount, duration_months,
                parties, modifications
            ) FROM STDIN (FORMAT BINARY)
            """, token))
        {
            var document = records.Current.Document;
            do
            {
                if (records.Current.Document != document)
                    throw new InvalidDataException("Le flux DECP mélange plusieurs éditions.");

                var contract = records.Current.Contract;
                await import.StartRowAsync(token);
                await import.WriteAsync(++occurrences, NpgsqlDbType.Integer, token);
                await WriteTextAsync(contract.Evidence.ExternalId);
                await WriteTextAsync(contract.ContractKey);
                await WriteTextAsync(contract.VersionKey);
                await WriteTextAsync(contract.MarketId);
                await WriteTextAsync(contract.Evidence.Locator);
                await WriteTextAsync(contract.Buyer.Identifier);
                await import.WriteAsync(contract.Buyer.IdentifierValid, NpgsqlDbType.Boolean, token);
                await WriteTextAsync(contract.Provider);
                await WriteTextAsync(contract.Nature);
                await WriteTextAsync(contract.Subject);
                await WriteTextAsync(contract.Cpv);
                await WriteTextAsync(contract.Procedure);
                await WriteValueAsync(contract.NotificationDate, NpgsqlDbType.Date);
                await WriteValueAsync(contract.PublicationDate, NpgsqlDbType.Date);
                await WriteValueAsync(contract.Amount, NpgsqlDbType.Numeric);
                await WriteValueAsync(contract.DurationMonths, NpgsqlDbType.Integer);
                await import.WriteAsync(JsonSerializer.Serialize(Parties(contract), NestedRows), NpgsqlDbType.Jsonb, token);
                await import.WriteAsync(JsonSerializer.Serialize(contract.Modifications.Select(entry => new
                {
                    entry.Key, entry.Number, entry.Locator, entry.NotificationDate, entry.PublicationDate, entry.Amount, entry.DurationMonths
                }), NestedRows), NpgsqlDbType.Jsonb, token);
            } while (await records.MoveNextAsync());

            await import.CompleteAsync(token);

            Task WriteTextAsync(string? value) => value is null
                ? import.WriteNullAsync(token)
                : import.WriteAsync(value, NpgsqlDbType.Text, token);

            Task WriteValueAsync<T>(T? value, NpgsqlDbType type) where T : struct => value is { } known
                ? import.WriteAsync(known, type, token)
                : import.WriteNullAsync(token);
        }

        var contracts = await connection.QuerySingleAsync<int>(new CommandDefinition(
            "SELECT count(DISTINCT contract_key)::integer FROM public_contract_stage",
            transaction: transaction, cancellationToken: token));
        return (occurrences, contracts);
    }

    public static async Task ValidateReplacementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid previousBatchId, CancellationToken token)
    {
        var missing = await connection.QuerySingleAsync<int>(new CommandDefinition(
            """
            SELECT count(DISTINCT contract.contract_key)::integer
            FROM ingestion.public_contract_observation AS contract
            JOIN ingestion.observation AS evidence ON evidence.id = contract.observation_id
            WHERE contract.batch_id = @previousBatchId AND NOT EXISTS (
                SELECT FROM public_contract_stage AS staged WHERE staged.contract_key = contract.contract_key
            ) AND NOT EXISTS (
                SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
                AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
                    evidence.external_id, contract.version_key, contract.contract_key,
                    'decp:organization:siret:' || contract.buyer_siret
                )
            )
            """, new { previousBatchId }, transaction, cancellationToken: token));
        if (missing > 0)
            throw new InvalidDataException($"L’édition DECP omet {missing} marchés qui restent attestés dans l’édition précédente.");
    }

    public static async Task<int> PersistAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        int occurrences, CancellationToken token)
    {
        var saved = 0;
        for (var first = 1; first <= occurrences; first += ContractsPerWrite)
        {
            saved += await connection.QuerySingleAsync<int>(new CommandDefinition(Persist,
                new { batchId, first, end = first + ContractsPerWrite }, transaction, cancellationToken: token));
        }
        return saved;
    }

    private static IEnumerable<PartyRow> Parties(PublicContractObservation contract)
    {
        yield return new PartyRow("buyer", null, contract.Buyer);
        foreach (var party in contract.Holders)
            yield return new PartyRow("holder", null, party);
        foreach (var modification in contract.Modifications)
        {
            foreach (var party in modification.Holders)
                yield return new PartyRow("holder", modification.Key, party);
        }
    }

    private sealed record PartyRow(string Role, string? ModificationKey, ProcurementParty Party);

    private const string Create = """
        CREATE TEMP TABLE public_contract_stage (
            ordinal integer PRIMARY KEY,
            observation_id bigint NOT NULL DEFAULT nextval('ingestion.observation_id_seq'::regclass),
            external_id text NOT NULL,
            contract_key text NOT NULL,
            version_key text NOT NULL,
            market_id text NOT NULL,
            locator text NOT NULL,
            buyer_siret text NOT NULL,
            buyer_identifier_valid boolean NOT NULL,
            provider text,
            nature text,
            subject text,
            cpv text,
            procedure text,
            notification_date date,
            publication_date date,
            amount numeric,
            duration_months integer,
            parties jsonb NOT NULL,
            modifications jsonb NOT NULL,
            suppressed boolean NOT NULL DEFAULT false
        ) ON COMMIT DROP
        """;

    private const string Persist = """
        UPDATE public_contract_stage AS staged SET suppressed = true
        WHERE staged.ordinal >= @first AND staged.ordinal < @end AND EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
              AND withdrawal.scope = 'observation'
              AND withdrawal.external_id IN (
                  staged.external_id, staged.version_key, staged.contract_key, 'decp:organization:siret:' || staged.buyer_siret
              )
        );

        INSERT INTO ingestion.observation (id, batch_id, external_id, source_record_id, kind, locator,
            assertion_kind, visibility, document_references) OVERRIDING SYSTEM VALUE
        SELECT observation_id, @batchId, external_id, contract_key, 'public_contract', locator, 'official_record', 'public', '{}'
        FROM public_contract_stage WHERE ordinal >= @first AND ordinal < @end AND NOT suppressed;

        INSERT INTO ingestion.public_contract_observation (
            observation_id, batch_id, contract_key, version_key, market_id, buyer_siret, buyer_identifier_valid,
            provider, nature, subject, cpv, procedure, notification_date, publication_date, amount, duration_months)
        SELECT observation_id, @batchId, contract_key, version_key, market_id, buyer_siret, buyer_identifier_valid,
               provider, nature, subject, cpv, procedure, notification_date, publication_date, amount, duration_months
        FROM public_contract_stage WHERE ordinal >= @first AND ordinal < @end AND NOT suppressed;

        INSERT INTO ingestion.public_contract_modification (
            observation_id, modification_ordinal, modification_key, number, locator,
            notification_date, publication_date, amount, duration_months)
        SELECT staged.observation_id, change.ordinal, detail.key, detail.number, detail.locator,
               detail.notification_date, detail.publication_date, detail.amount, detail.duration_months
        FROM public_contract_stage AS staged
        CROSS JOIN LATERAL jsonb_array_elements(staged.modifications) WITH ORDINALITY AS change(attributes, ordinal)
        CROSS JOIN LATERAL jsonb_to_record(change.attributes) AS detail(key text, number integer, locator text,
            notification_date date, publication_date date, amount numeric, duration_months integer)
        WHERE staged.ordinal >= @first AND staged.ordinal < @end AND NOT staged.suppressed AND NOT EXISTS (
            SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
              AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
                  detail.key, staged.contract_key || ':modification:' || detail.number
              )
        );

        INSERT INTO ingestion.public_contract_party (
            observation_id, batch_id, contract_key, version_key, party_ordinal, modification_key, role,
            identifier_type, identifier, identifier_valid, siren, siret, locator, observation_key)
        SELECT staged.observation_id, @batchId, staged.contract_key, staged.version_key, entry.ordinal,
               entry.attributes ->> 'modification_key', entry.attributes ->> 'role',
               party.identifier_type, party.identifier, party.identifier_valid, party.siren, party.siret, party.locator,
               'decp:party:' || staged.external_id || ':' || party.locator
        FROM public_contract_stage AS staged
        CROSS JOIN LATERAL jsonb_array_elements(staged.parties) WITH ORDINALITY AS entry(attributes, ordinal)
        CROSS JOIN LATERAL jsonb_to_record(entry.attributes -> 'party') AS party(
            identifier_type text, identifier text, identifier_valid boolean, siren text, siret text, locator text)
        WHERE staged.ordinal >= @first AND staged.ordinal < @end AND NOT staged.suppressed
          AND NOT EXISTS (
              SELECT FROM ingestion.withdrawal AS withdrawal WHERE withdrawal.source = 'decp'
                AND withdrawal.scope = 'observation' AND withdrawal.external_id IN (
                    'decp:party:' || staged.external_id || ':' || party.locator,
                    'decp:organization:' || lower(party.identifier_type) || ':' || party.identifier
                )
          ) AND ((entry.attributes ->> 'modification_key') IS NULL OR EXISTS (
              SELECT FROM ingestion.public_contract_modification
              WHERE observation_id = staged.observation_id AND modification_key = entry.attributes ->> 'modification_key'
          ));

        SELECT count(*)::integer FROM public_contract_stage WHERE ordinal >= @first AND ordinal < @end AND NOT suppressed;
        """;
}
