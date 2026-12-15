using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;
using NpgsqlTypes;

namespace Demotrack.Canonical.Ingestion;

internal static class ParliamentAmendments
{
    // Include the first filing locator even when AMELI rectifies the text on the same day.
    internal const string SenatVersionSuffix = ":v3";
    private const int GroupSize = 2_000;

    internal static int MinimumYear(string source) => source == AmendmentsConnector.SenatSource ? 2001 : 2024;

    internal static bool TryYear(string source, string selector, int currentYear, out int year) =>
        int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out year) &&
        selector.Length == 4 && year >= MinimumYear(source) && year <= currentYear;

    internal static string Scope(int year) => year.ToString("D4", CultureInfo.InvariantCulture);

    internal static async Task<SnapshotResult> ImportAsync(SnapshotStore store, AmendmentsConnector connector,
        string source, int year, CancellationToken token)
    {
        var start = new DateOnly(year, 1, 1);
        var end = new DateOnly(year, 12, 31);
        var (stream, url) = source switch
        {
            AmendmentsConnector.AssembleeSource => (connector.ReadAssembleeAsync(start, end, token), AmendmentsConnector.AssembleeUrl),
            AmendmentsConnector.SenatSource => (connector.ReadSenatAsync(start, end, token), AmendmentsConnector.SenatUrl),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        var scope = Scope(year);
        await using var cursor = stream.GetAsyncEnumerator(token);
        if (!await cursor.MoveNextAsync())
            throw new InvalidDataException("Aucun amendement parlementaire exploitable dans cette édition.");

        var file = cursor.Current.Document;
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (file.Id != $"{source}:{file.Sha256}" || file.Url != url ||
            !DateTimeOffset.TryParse(file.PublishedAt, CultureInfo.InvariantCulture, styles, out var updatedAt))
            throw new InvalidDataException("L’archive d’amendements ou sa date de modification est invalide.");

        var edition = updatedAt.ToString("O", CultureInfo.InvariantCulture);
        var version = $"{file.ExternalId}:{scope}:{edition}";
        if (source == AmendmentsConnector.SenatSource)
            version += SenatVersionSuffix;
        var document = new ObservationDocument($"archive:{source}:{scope}", version,
            file.Producer, file.Title, file.Url, file.License,
            DateTimeOffset.Parse(file.CollectedAt, CultureInfo.InvariantCulture, styles), null, file.Sha256, updatedAt);
        var snapshot = new ObservationSnapshot(source, document, [], 0, 0,
            new Dictionary<string, int> { ["amendment"] = 1, ["amendment_author"] = 0 });
        return await store.AcceptAsync(snapshot, token, amendments: cursor, scope: scope);
    }

    internal static async Task<(int Amendments, int Authors, int Saved)> WriteAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid batchId, string source, IAsyncEnumerator<ParliamentaryAmendment> cursor,
        CancellationToken token)
    {
        var isSenat = source == AmendmentsConnector.SenatSource;
        var chamber = isSenat ? SenatConnector.Source : AssembleeConnector.Source;
        var file = cursor.Current.Document;
        var excludedAuthors = (await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT external_id
            FROM ingestion.withdrawal
            WHERE source = @source AND scope = 'observation' AND starts_with(external_id, 'amendment-author:')
            """, new { source }, transaction, cancellationToken: token))).ToHashSet(StringComparer.Ordinal);

        var amendments = 0;
        var authors = 0;
        var saved = 0;
        var group = new List<(string Key, ParliamentaryAmendment Amendment)>(GroupSize);
        var more = true;
        while (more)
        {
            group.Clear();
            do
            {
                var row = cursor.Current;
                if (row.Document != file || row.Date is null)
                    throw new InvalidDataException("L’amendement doit appartenir à l’archive en cours et avoir une date de dépôt.");
                var key = isSenat ? $"{Uri.EscapeDataString(row.TextId)}:{Uri.EscapeDataString(row.Number)}" : row.ExternalId;
                group.Add((key, row));
                amendments++;
                authors += row.Signatories.Count;
                more = await cursor.MoveNextAsync();
            } while (more && group.Count < GroupSize);

            var aliases = group.SelectMany(row => (row.Amendment.ProviderIds ?? [row.Amendment.ExternalId])
                .Select(providerId => (ProviderId: providerId, row.Key))).ToArray();
            var providerIds = aliases.Select(alias => alias.ProviderId).ToArray();
            var amendmentKeys = aliases.Select(alias => alias.Key).ToArray();
            var rows = JsonSerializer.Serialize(group.Select(row => new
            {
                id = row.Key,
                provider_id = row.Amendment.ExternalId,
                text_key = row.Amendment.TextId,
                number = row.Amendment.Number,
                filed_on = row.Amendment.Date,
                result = row.Amendment.Status,
                url = row.Amendment.Url,
                locator = row.Amendment.Locator
            }));
            Dictionary<string, long> ids;
            using (var written = await connection.QueryMultipleAsync(new CommandDefinition(WriteAmendments,
                new { batchId, source, providerIds, amendmentKeys, rows }, transaction, cancellationToken: token)))
            {
                if (await written.ReadSingleAsync<bool>())
                    throw new InvalidDataException("Un identifiant d’amendement officiel désigne plusieurs amendements dans la source.");
                ids = (await written.ReadAsync<(string Key, long Id)>()).ToDictionary(row => row.Key, row => row.Id);
            }
            saved += ids.Count;
            if (ids.Count == 0)
                continue;

            await using var copy = await connection.BeginBinaryImportAsync("""
                COPY ingestion.parliament_amendment_author
                    (batch_id, amendment_id, actor_key, external_id, role, locator, provider_rank)
                FROM STDIN (FORMAT BINARY)
                """, token);
            foreach (var (amendmentKey, amendment) in group)
            {
                if (!ids.TryGetValue(amendmentKey, out var amendmentId))
                    continue;

                foreach (var signatory in amendment.Signatories)
                {
                    var actorKey = $"{chamber}:person:{signatory.ActorId}";
                    var key = $"amendment-author:{amendmentKey}:{actorKey}";
                    if (excludedAuthors.Contains(key))
                        continue;

                    await copy.StartRowAsync(token);
                    await copy.WriteAsync(batchId, NpgsqlDbType.Uuid, token);
                    await copy.WriteAsync(amendmentId, NpgsqlDbType.Bigint, token);
                    await copy.WriteAsync(actorKey, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(key, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(signatory.Role, NpgsqlDbType.Text, token);
                    await copy.WriteAsync(signatory.Locator, NpgsqlDbType.Text, token);
                    if (signatory.ProviderRank is { } rank)
                        await copy.WriteAsync(rank, NpgsqlDbType.Integer, token);
                    else
                        await copy.WriteNullAsync(token);
                }
            }
            saved += checked((int)await copy.CompleteAsync(token));
        }

        await connection.ExecuteAsync(new CommandDefinition(PublishLatest, new { batchId }, transaction,
            cancellationToken: token));
        return (amendments, authors, saved);
    }

    private const string WriteAmendments = """
        INSERT INTO ingestion.parliament_amendment_provider_key (source, provider_id, amendment_key)
        SELECT @source, official.provider_id, official.amendment_key
        FROM unnest(@providerIds, @amendmentKeys) AS official(provider_id, amendment_key)
        ON CONFLICT (source, provider_id) DO NOTHING;

        SELECT EXISTS (
            SELECT FROM unnest(@providerIds, @amendmentKeys) AS official(provider_id, amendment_key)
            JOIN ingestion.parliament_amendment_provider_key AS alias
              ON (alias.source, alias.provider_id) = (@source, official.provider_id)
            WHERE alias.amendment_key <> official.amendment_key
        );

        INSERT INTO ingestion.withdrawal (source, scope, external_id, recorded_at)
        SELECT @source, 'observation', alias.amendment_key, min(withdrawal.recorded_at)
        FROM ingestion.withdrawal AS withdrawal
        JOIN ingestion.parliament_amendment_provider_key AS alias
          ON (alias.source, alias.provider_id) = (withdrawal.source, withdrawal.external_id)
        WHERE withdrawal.source = @source AND alias.amendment_key <> alias.provider_id
          AND alias.amendment_key = ANY(@amendmentKeys)
        GROUP BY alias.amendment_key
        ON CONFLICT DO NOTHING;

        WITH supplied AS (
            SELECT * FROM jsonb_to_recordset(@rows::jsonb) AS a(
                id text, provider_id text, text_key text, number text, filed_on date, result text, url text, locator text)
        ), inserted AS (
            INSERT INTO ingestion.observation (batch_id, external_id, source_record_id, kind, locator,
                assertion_kind, visibility, document_references)
            SELECT @batchId, id, provider_id, 'amendment', locator, 'official_record', 'public', '{}'
            FROM supplied
            WHERE NOT EXISTS (
                SELECT FROM ingestion.withdrawal AS w
                WHERE w.source = @source AND w.external_id IN (supplied.id, supplied.provider_id)
            )
            RETURNING id, external_id
        ), details AS (
            INSERT INTO ingestion.parliament_amendment_observation
                (observation_id, batch_id, provider_id, text_key, amendment_number, filed_on, result, record_url)
            SELECT inserted.id, @batchId, supplied.provider_id, supplied.text_key, supplied.number,
                   supplied.filed_on, supplied.result, supplied.url
            FROM inserted JOIN supplied ON supplied.id = inserted.external_id
        )
        SELECT external_id, id FROM inserted;
        """;

    private const string PublishLatest = """
        INSERT INTO ingestion.parliament_amendment_latest AS current (
            source, amendment_key, edition_updated_at, revision, batch_id, observation_id)
        SELECT batch.source, proof.external_id, document.provider_updated_at, batch.revision,
               batch.id, amendment.observation_id
        FROM ingestion.parliament_amendment_observation AS amendment
        JOIN ingestion.observation AS proof ON proof.id = amendment.observation_id
        JOIN ingestion.batch AS batch ON batch.id = amendment.batch_id
        JOIN ingestion.document AS document ON document.id = batch.document_id
        WHERE amendment.batch_id = @batchId
        ON CONFLICT (source, amendment_key) DO UPDATE
        SET edition_updated_at = EXCLUDED.edition_updated_at, revision = EXCLUDED.revision,
            batch_id = EXCLUDED.batch_id, observation_id = EXCLUDED.observation_id, removed = false
        WHERE (EXCLUDED.edition_updated_at, EXCLUDED.revision) > (current.edition_updated_at, current.revision);

        UPDATE ingestion.parliament_amendment_latest AS current
        SET edition_updated_at = document.provider_updated_at, revision = incoming.revision, removed = true
        FROM ingestion.batch AS former, ingestion.batch AS incoming
        JOIN ingestion.document AS document ON document.id = incoming.document_id
        WHERE incoming.id = @batchId AND former.id <> incoming.id
          AND (former.source, former.publication_scope) = (incoming.source, incoming.publication_scope)
          AND (current.source, current.batch_id) = (former.source, former.id)
          AND (document.provider_updated_at, incoming.revision) > (current.edition_updated_at, current.revision);
        """;
}
