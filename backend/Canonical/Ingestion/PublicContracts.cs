using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal sealed class PublicContracts(IAsyncEnumerator<DecpRecord> records, Func<(int Received, int Rejected)> counts)
{
    private const int ContractsPerWrite = 2_000;
    private static readonly JsonSerializerOptions NestedRows = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static async Task<SnapshotResult> ImportAsync(SnapshotStore store, DecpConnector connector, TimeProvider clock,
        string? period, CancellationToken token)
    {
        if (period is null)
        {
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            period = (await connector.ReadEditionsAsync(today, [], token)).Single().Month;
        }
        (int Received, int Rejected) totals = default;
        await using var cursor = connector.ReadAsync(period, token, reportCounts: (n, rejected) => totals = (n, rejected))
            .GetAsyncEnumerator(token);
        if (!await cursor.MoveNextAsync())
            throw new InvalidDataException("Aucun marché DECP muni d’un identifiant acheteur exploitable.");

        var snapshot = new ObservationSnapshot(DecpConnector.Source, ReadDocument(period, cursor.Current.Document),
            [], 0, 0, new Dictionary<string, int>());
        return await store.AcceptAsync(snapshot, token, scope: period, contracts: new PublicContracts(cursor, () => totals));
    }

    private static ObservationDocument ReadDocument(string period, SourceDocument source)
    {
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParse(source.PublishedAt, CultureInfo.InvariantCulture, styles, out var updatedAt))
        {
            throw new InvalidDataException("La date de dernière modification de l’archive DECP est absente ou invalide.");
        }

        var collectedAt = DateTimeOffset.Parse(source.CollectedAt, CultureInfo.InvariantCulture, styles);
        var edition = updatedAt.ToString("O", CultureInfo.InvariantCulture);
        return new ObservationDocument($"archive:decp:{period}", $"{source.ExternalId}:{edition}:{source.Sha256}",
            source.Producer, source.Title, source.Url, source.License, collectedAt, PublishedOn: null, source.Sha256,
            updatedAt);
    }

    public async Task<(int Contracts, int Occurrences, int Saved, int Received, int Rejected)> WriteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId, string period, Guid? previous,
        CancellationToken token)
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

                var contract = records.Current;
                var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(contract.MarketId)));
                var key = $"decp:contract:{contract.BuyerSiret}:{hash}";
                var version = $"{key}:{contract.VersionHash}";
                await import.StartRowAsync(token);
                await import.WriteAsync(++occurrences, NpgsqlDbType.Integer, token);
                await WriteTextAsync($"{version}:{period}:{contract.Locator}");
                await WriteTextAsync(key);
                await WriteTextAsync(version);
                await WriteTextAsync(contract.MarketId);
                await WriteTextAsync(contract.Locator);
                await WriteTextAsync(contract.BuyerSiret);
                await import.WriteAsync(contract.BuyerIdentifierValid, NpgsqlDbType.Boolean, token);
                await WriteTextAsync(contract.Provider);
                await WriteTextAsync(contract.Nature);
                await WriteTextAsync(contract.Objet);
                await WriteTextAsync(contract.CodeCpv);
                await WriteTextAsync(contract.Procedure);
                await WriteValueAsync(contract.DateNotification, NpgsqlDbType.Date);
                await WriteValueAsync(contract.DatePublication, NpgsqlDbType.Date);
                await WriteValueAsync(contract.Montant, NpgsqlDbType.Numeric);
                await WriteValueAsync(contract.DureeMois, NpgsqlDbType.Integer);
                await import.WriteAsync(JsonSerializer.Serialize(Parties(contract, version), NestedRows), NpgsqlDbType.Jsonb, token);
                await import.WriteAsync(JsonSerializer.Serialize(contract.Modifications.Select(entry => new
                {
                    Key = ModificationKey(contract, version, entry),
                    Number = entry.Id,
                    entry.Locator,
                    NotificationDate = entry.DateNotification,
                    PublicationDate = entry.DatePublication,
                    Amount = entry.Montant,
                    DurationMonths = entry.DureeMois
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
        var (received, rejected) = counts();
        if (rejected < 0 || received - rejected != occurrences)
            throw new InvalidDataException("Le nombre d’occurrences DECP ne correspond pas au bilan du fichier.");
        if (previous is { } previousBatchId)
            await ValidateReplacementAsync(connection, transaction, previousBatchId, token);

        var saved = 0;
        for (var first = 1; first <= occurrences; first += ContractsPerWrite)
        {
            saved += await connection.QuerySingleAsync<int>(new CommandDefinition(Persist,
                new { batchId, first, end = first + ContractsPerWrite }, transaction, cancellationToken: token));
        }
        return (contracts, occurrences, saved, received, rejected);
    }

    private static async Task ValidateReplacementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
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

    private static string ModificationKey(DecpRecord contract, string version, DecpModification modification) =>
        version + ":" + modification.Locator[contract.Locator.Length..];

    private static IEnumerable<object> Parties(DecpRecord contract, string version)
    {
        static object Party(string role, string? modificationKey, DecpTitulaire holder) => new
        {
            role,
            modificationKey,
            party = new
            {
                IdentifierType = holder.TypeIdentifiant,
                Identifier = holder.Id,
                holder.IdentifierValid,
                Siren = holder.IdentifierValid && holder.TypeIdentifiant is "SIREN" or "SIRET" ? holder.Id[..9] : null,
                Siret = holder.IdentifierValid && holder.TypeIdentifiant == "SIRET" ? holder.Id : null,
                holder.Locator
            }
        };
        yield return Party("buyer", null, new DecpTitulaire("SIRET", contract.BuyerSiret, contract.BuyerIdentifierValid,
            contract.Locator + ".acheteur.id"));
        foreach (var holder in contract.Titulaires)
            yield return Party("holder", null, holder);
        foreach (var modification in contract.Modifications)
        {
            foreach (var holder in modification.Titulaires)
                yield return Party("holder", ModificationKey(contract, version, modification), holder);
        }
    }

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
                  detail.key, staged.contract_key || ':modification:' || detail.number,
                  staged.external_id || ':modification:' || change.ordinal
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
