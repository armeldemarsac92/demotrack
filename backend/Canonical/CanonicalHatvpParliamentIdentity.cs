using System.Globalization;
using System.Net;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalHatvpParliamentIdentity(
    NpgsqlDataSource dataSource, HatvpParliamentReferences provider, TimeProvider clock,
    ILogger<CanonicalHatvpParliamentIdentity> logger)
{
    public const string Source = "hatvp-parliament-proofs";
    public const int BatchLimit = 96;
    private const string IndexMappingVersion = "2";
    // The qualified national catalogue carried 1,574 eligible references across the two chambers.
    private const int MinimumCatalogueReferences = 1000;
    private const int MinimumCatalogueContinuityPercent = 80;
    private const string XmlPrefix = "hatvp:parliament-xml:";
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(250);

    public async Task<(int Checked, Exception? Failure)> CollectAsync(int limit, CancellationToken token, CollectionLease? lease = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, BatchLimit);

        var observedAt = clock.GetUtcNow().UtcDateTime;
        var index = await provider.ReadListAsync(token);
        var indexId = await StoreIndexAsync(index, observedAt, lease, token);
        if (indexId is null)
            return (0, null);

        var references = index.References.ToDictionary(reference => reference.Id, StringComparer.Ordinal);
        var pending = await PendingAsync(indexId.Value, limit, token);
        var checkedCount = 0;
        var attempts = 0;
        Exception? failure = null;
        foreach (var check in pending)
        {
            if (attempts > 0)
                await Task.Delay(RequestInterval, clock, token);

            var reference = references[check.Id];
            attempts++;
            ProofCheck result;
            try
            {
                result = await ReadProofAsync(reference, token);
            }
            catch (HttpRequestException error)
            {
                // Publish any checks already committed before reporting the provider failure.
                failure = error;
                break;
            }

            var outcome = await StoreCheckAsync(index.Document, indexId.Value, check, reference, result, lease, token);
            if (outcome == "checked")
                checkedCount++;
            if (result.Failure is not null)
            {
                failure = result.Failure;
                break;
            }
            if (outcome is null)
                break;
        }

        logger.LogInformation("Références parlementaires HATVP. {References} références, {Attempts} téléchargements, {Checked} XML vérifiés.",
            references.Count, attempts, checkedCount);
        return (checkedCount, failure);
    }

    private async Task<long?> StoreIndexAsync(HatvpParliamentReferenceList index, DateTime observedAt,
        CollectionLease? lease, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var previous = await LockIndexAsync(connection, transaction, lease, token);
        if (previous is not null && previous.ObservedAt >= observedAt)
            return null;

        var document = index.Document;
        if (await DocumentWithdrawnAsync(connection, transaction, [document.Id], token))
            return null;
        if (index.References.Count < MinimumCatalogueReferences)
            throw new InvalidDataException("L’index HATVP contient trop peu de références parlementaires.");

        // Re-evaluate the membership of unchanged CSV bytes when stricter parsing rules are introduced.
        await SetProofInputOriginAsync(connection, transaction, lease, token);
        var indexId = await StoreDocumentAsync(connection, transaction, document.Id, $"{document.Filename}:v{IndexMappingVersion}", document,
            document.Title, document.Url, ParseTime(document.CollectedAt), document.Sha256, lease, token);
        if (indexId != previous?.DocumentId)
        {
            var references = index.References;
            var actors = references.Select(reference => reference.ActorId).ToArray();
            var dossiers = references.Select(reference => reference.DossierUrl).ToArray();
            if (previous is not null && !await connection.QuerySingleAsync<bool>(new CommandDefinition("""
                WITH previous_references AS MATERIALIZED (
                    SELECT reference.actor_key, reference.dossier_url
                    FROM ingestion.hatvp_parliament_index_entry AS entry
                    JOIN ingestion.hatvp_parliament_reference AS reference ON reference.id = entry.reference_id
                    WHERE entry.index_id = @previousId
                ), previous_dossiers AS (
                    SELECT DISTINCT actor_key, dossier_url FROM previous_references
                ), matching_dossiers AS (
                    SELECT * FROM previous_dossiers INTERSECT SELECT * FROM unnest(@actors, @dossiers)
                )
                SELECT @count * 100 >= (SELECT count(*) FROM previous_references) * @minimum
                   AND (SELECT count(*) FROM matching_dossiers) * 100 >= (SELECT count(*) FROM previous_dossiers) * @minimum
                """, new { previousId = previous.DocumentId, count = references.Count, actors, dossiers,
                    minimum = MinimumCatalogueContinuityPercent }, transaction, cancellationToken: token)))
                throw new InvalidDataException("L’index HATVP a perdu une part importante des références ou dossiers parlementaires.");

            await connection.ExecuteAsync(new CommandDefinition("""
                WITH incoming AS MATERIALIZED (
                    SELECT * FROM unnest(@ids, @actors, @dossiers, @filenames, @locators)
                        AS row(id, actor_key, dossier_url, xml_filename, locator)
                ), persisted AS (
                    INSERT INTO ingestion.hatvp_parliament_reference AS reference
                        (id, actor_key, dossier_url, xml_filename, last_index_id, active_since)
                    SELECT id, actor_key, dossier_url, xml_filename, @indexId, @observedAt FROM incoming
                    ON CONFLICT (id) DO UPDATE SET last_index_id = EXCLUDED.last_index_id,
                        active_since = CASE WHEN reference.last_index_id = @previousId THEN reference.active_since
                            ELSE EXCLUDED.active_since END
                    RETURNING id
                )
                INSERT INTO ingestion.hatvp_parliament_index_entry (index_id, reference_id, locator)
                SELECT @indexId, persisted.id, incoming.locator FROM persisted JOIN incoming USING (id)
                ON CONFLICT (index_id, reference_id) DO NOTHING
                """, new
            {
                indexId, observedAt, previousId = previous?.DocumentId,
                ids = references.Select(reference => reference.Id).ToArray(),
                actors, dossiers,
                filenames = references.Select(reference => reference.XmlFilename).ToArray(),
                locators = references.Select(reference => reference.Locator).ToArray()
            }, transaction, cancellationToken: token));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.hatvp_parliament_index (source, document_id, observed_at) VALUES (@Source, @indexId, @observedAt)
            ON CONFLICT (source) DO UPDATE SET document_id = EXCLUDED.document_id, observed_at = EXCLUDED.observed_at
            """, new { Source, indexId, observedAt }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return indexId;
    }

    private async Task<IEnumerable<PendingCheck>> PendingAsync(long indexId, int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QueryAsync<PendingCheck>(new CommandDefinition("""
            WITH staff_names AS MATERIALIZED (
                SELECT DISTINCT person.normalized_name
                FROM read_model.declared_parliamentary_employment AS employment
                JOIN read_model.projected_identity AS person ON person.entity_id = employment.person_id
            ), actor_proofs AS MATERIALIZED (
                SELECT actor_key, normalized_name
                FROM read_model.hatvp_parliament_actor_proof
            ), actors AS MATERIALIZED (
                SELECT actor.actor_key, bool_or(staff.normalized_name IS NOT NULL) AS priority
                FROM actor_proofs AS actor
                LEFT JOIN staff_names AS staff ON staff.normalized_name = actor.normalized_name
                GROUP BY actor.actor_key
            ), due AS MATERIALIZED (
                SELECT reference.id, reference.check_revision, reference.active_since, reference.next_check_at, actors.priority,
                       parent.batch_id AS export_batch_id, edition.invalidated,
                       row_number() OVER (PARTITION BY reference.actor_key ORDER BY
                           edition.invalidated DESC, reference.next_check_at NULLS FIRST,
                           reference.active_since, reference.id) AS actor_rank
                FROM ingestion.active_hatvp_parliament_reference AS reference
                JOIN actors USING (actor_key)
                CROSS JOIN ingestion.current_hatvp_parliament_export AS parent
                LEFT JOIN ingestion.hatvp_parliament_xml_proof AS prior
                    ON (prior.reference_id, prior.document_id) = (reference.id, reference.xml_document_id)
                CROSS JOIN LATERAL (
                    SELECT reference.checked_export_matched AND reference.checked_export_batch_id <> parent.batch_id
                        AND NOT EXISTS (SELECT FROM ingestion.declaration_observation AS current
                            WHERE (current.batch_id, current.provider_id, current.provider_version) =
                                (parent.batch_id, prior.declaration_id, prior.declaration_version)) AS invalidated
                ) AS edition
                WHERE reference.last_index_id = @indexId AND reference.outcome IS DISTINCT FROM 'withdrawn'
                  AND (reference.checked_at IS NULL OR reference.checked_at < reference.active_since
                    OR reference.next_check_at <= statement_timestamp() OR edition.invalidated)
            ), prioritized AS MATERIALIZED (
                SELECT * FROM due WHERE priority
                ORDER BY invalidated DESC, actor_rank, next_check_at NULLS FIRST, active_since, id LIMIT @priorityLimit
            ), catch_up AS (
                SELECT * FROM due WHERE NOT EXISTS (SELECT FROM prioritized WHERE prioritized.id = due.id)
                ORDER BY invalidated DESC, actor_rank, next_check_at NULLS FIRST, active_since, id
                LIMIT (@limit - (SELECT count(*) FROM prioritized))
            )
            SELECT id, check_revision AS "Revision", active_since AS "ActiveSince", export_batch_id AS "ExportBatchId" FROM (
                SELECT prioritized.*, 0 AS lane FROM prioritized
                UNION ALL SELECT catch_up.*, 1 FROM catch_up
            ) AS selected ORDER BY invalidated DESC, lane, actor_rank, next_check_at NULLS FIRST, active_since, id
            """, new { indexId, limit, priorityLimit = limit * 3 / 4 }, cancellationToken: token));
    }

    private async Task<string?> StoreCheckAsync(SourceDocument index, long indexId, PendingCheck check,
        HatvpParliamentReference reference, ProofCheck result, CollectionLease? lease, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var current = await LockIndexAsync(connection, transaction, lease, token);
        if (current?.DocumentId != indexId)
            return null;

        var applicable = await connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.active_hatvp_parliament_reference
                CROSS JOIN ingestion.current_hatvp_parliament_export AS parent
                WHERE id = @Id AND check_revision = @Revision AND active_since = @ActiveSince
                  AND parent.batch_id = @ExportBatchId
            )
            """, check, transaction, cancellationToken: token));
        if (!applicable)
            return null;

        await SetProofInputOriginAsync(connection, transaction, lease, token);
        long? xmlId = null;
        var outcome = result.Outcome;
        if (result.Proof is { } proof)
        {
            var tupleId = proof.Uuid.ToString("D");
            var version = proof.DeclarationVersion;
            var xmlKey = XmlPrefix + proof.Sha256;
            var withdrawnKeys = new[] { xmlKey, $"hatvp:parliament-references:{reference.XmlFilename}:{proof.Sha256}",
                tupleId, $"hatvp:parliament-tuple:{tupleId}:{version}" };
            if (await DocumentWithdrawnAsync(connection, transaction, withdrawnKeys, token))
            {
                outcome = "withdrawn";
            }
            else
            {
                var url = "https://www.hatvp.fr/livraison/dossiers/" + Uri.EscapeDataString(reference.XmlFilename);
                xmlId = await StoreDocumentAsync(connection, transaction, xmlKey, reference.Id, index,
                    "Déclaration d’intérêts parlementaire", url, ParseTime(proof.CollectedAt), proof.Sha256, lease, token);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ingestion.hatvp_parliament_xml_proof (reference_id, document_id, declaration_id, declaration_version)
                    VALUES (@Id, @xmlId, @tupleId, @version) ON CONFLICT (reference_id, document_id) DO NOTHING
                    """, new { check.Id, xmlId, tupleId, version }, transaction, cancellationToken: token));
            }
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.hatvp_parliament_reference AS reference
            SET check_revision = check_revision + 1, checked_at = statement_timestamp(),
                next_check_at = statement_timestamp() + @Delay, outcome = @outcome,
                checked_export_batch_id = @ExportBatchId,
                checked_export_matched = EXISTS (
                    SELECT FROM ingestion.hatvp_parliament_xml_proof AS proof
                    JOIN ingestion.declaration_observation AS filing ON (filing.batch_id, filing.provider_id, filing.provider_version)
                        = (@ExportBatchId, proof.declaration_id, proof.declaration_version)
                    WHERE proof.reference_id = reference.id AND proof.document_id =
                        CASE WHEN @outcome = 'transient' THEN reference.xml_document_id ELSE @xmlId END
                ),
                xml_document_id = CASE WHEN @outcome = 'transient' THEN xml_document_id ELSE @xmlId END,
                proved_at = CASE WHEN @outcome = 'transient' THEN proved_at WHEN @xmlId IS NOT NULL THEN statement_timestamp() END,
                valid_until = CASE WHEN @outcome = 'transient' THEN valid_until
                    WHEN @xmlId IS NOT NULL THEN statement_timestamp() + interval '45 days' END
            WHERE id = @Id
            """, new { check.Id, check.ExportBatchId, outcome, result.Delay, xmlId }, transaction, cancellationToken: token));
        await transaction.CommitAsync(token);
        return outcome;
    }

    private async Task<ProofCheck> ReadProofAsync(HatvpParliamentReference reference, CancellationToken token)
    {
        try
        {
            var proof = await provider.ReadProofAsync(reference, token);
            return proof is null ? new("missing", TimeSpan.FromDays(7)) : new("checked", TimeSpan.FromDays(30), proof);
        }
        catch (InvalidDataException)
        {
            return new("invalid", TimeSpan.FromDays(7));
        }
        catch (Exception exception) when (exception is HttpRequestException
                { StatusCode: null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError }
            or IOException or TimeoutException)
        {
            // The scheduler applies exponential backoff. Keep the affected XML due for that next attempt.
            return new("transient", TimeSpan.FromSeconds(1), Failure: exception);
        }
    }

    private static async Task<IndexState?> LockIndexAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CollectionLease? lease, CancellationToken token)
    {
        await LockInputsAsync(connection, transaction, lease, token);
        return await connection.QuerySingleOrDefaultAsync<IndexState>(new CommandDefinition("""
            SELECT document_id AS "DocumentId", observed_at AS "ObservedAt" FROM ingestion.hatvp_parliament_index WHERE source = @Source
            """, new { Source }, transaction, cancellationToken: token));
    }

    internal static async Task LockInputsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CollectionLease? lease, CancellationToken token)
    {
        // Snapshot acceptance locks the HATVP source before fencing its provider lease.
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT 1 FROM ingestion.source WHERE key = 'hatvp' FOR SHARE;
            SELECT 1 FROM ingestion.source WHERE key = @Source FOR UPDATE
            """, new { Source }, transaction, cancellationToken: token));
        if (lease is not null)
            await CollectionScheduleStore.FenceAsync(connection, transaction, lease, token);
    }

    private static Task SetProofInputOriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CollectionLease? lease, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition(
        "SELECT set_config('demotrack.hatvp_proof_input_origin', @origin, true)",
        new { origin = lease is null ? "manual_import" : "scheduled_collection" },
        transaction, cancellationToken: token));

    private static Task<bool> DocumentWithdrawnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] keys, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.withdrawal WHERE source IN (@Source, 'hatvp') AND scope = 'document' AND external_id = ANY(@keys)
            )
            """, new { Source, keys }, transaction, cancellationToken: token));

    private static Task<long> StoreDocumentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string key, string version, SourceDocument provenance, string title, string url, DateTime collectedAt, string sha256,
        CollectionLease? lease, CancellationToken token) => connection.QuerySingleAsync<long>(new CommandDefinition("""
            WITH inserted AS (
                INSERT INTO ingestion.document (
                    source, external_id, version, producer, title, url, license, collected_at, sha256, introduction_origin
                )
                VALUES (@Source, @key, @version, @Producer, @title, @url, @License, @collectedAt, @sha256, @introductionOrigin)
                ON CONFLICT (source, external_id, version, sha256) DO NOTHING RETURNING id
            )
            SELECT id FROM inserted UNION ALL
            SELECT id FROM ingestion.document WHERE (source, external_id, version, sha256) = (@Source, @key, @version, @sha256)
            """, new
        {
            Source, key, version, provenance.Producer, title, url, provenance.License, collectedAt, sha256,
            introductionOrigin = SnapshotStore.ExecutionOrigin(null, scheduled: lease is not null, operatorSelected: false)
        },
        transaction, cancellationToken: token));

    private static DateTime ParseTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).UtcDateTime;

    private sealed record IndexState(long DocumentId, DateTime ObservedAt);
    private sealed record PendingCheck(string Id, long Revision, DateTime ActiveSince, Guid ExportBatchId);
    private sealed record ProofCheck(string Outcome, TimeSpan Delay, HatvpParliamentDeclarationProof? Proof = null,
        Exception? Failure = null);
}
