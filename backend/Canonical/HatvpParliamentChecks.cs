using System.Data;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HatvpParliamentChecks(
    NpgsqlDataSource dataSource, HatvpParliamentReferences provider, TimeProvider clock,
    ILogger<HatvpParliamentChecks> logger)
{
    internal const string Source = "hatvp-parliament-proofs";
    internal const int DefaultBatchSize = 24;
    internal const int BatchLimit = 96;
    internal const int MaxBatches = 4;
    private const string IndexMappingVersion = "2";
    // The qualified national catalogue carried 1,574 eligible references across the two chambers.
    private const int MinimumCatalogueReferences = 1000;
    private const int MinimumCatalogueContinuityPercent = 80;
    private const string XmlPrefix = "hatvp:parliament-xml:";
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(250);

    internal Task<int> CollectAsync(int limit, CancellationToken token, bool scheduled = false) =>
        CollectAsync(limit, 1, token, scheduled);

    internal async Task<int> CollectAsync(int limit, int batches, CancellationToken token, bool scheduled)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, BatchLimit);
        ArgumentOutOfRangeException.ThrowIfLessThan(batches, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batches, MaxBatches);

        await using var connection = await dataSource.OpenConnectionAsync(token);
        // Share one collector between the CLI and worker replicas without a transaction over HTTP.
        if (!await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT pg_try_advisory_lock(hashtextextended(@Source, 0))", new { Source }, cancellationToken: token)))
            return 0;

        try
        {
            var blockedUntil = await connection.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition("""
                SELECT blocked_until FROM knowledge.enrichment_provider_cooldown WHERE provider = @Source
                """, new { Source }, cancellationToken: token));
            if (blockedUntil - clock.GetUtcNow().UtcDateTime is { } delay && delay > TimeSpan.Zero)
                throw new HatvpRateLimitedException(delay);

            var origin = scheduled ? "scheduled_collection" : "manual_import";
            try
            {
                return await CollectIndexAsync(connection, limit, batches, origin, token);
            }
            catch (HatvpRateLimitedException error)
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO knowledge.enrichment_provider_cooldown AS provider (provider, blocked_until)
                    VALUES (@Source, @blockedUntil)
                    ON CONFLICT (provider) DO UPDATE
                    SET blocked_until = greatest(provider.blocked_until, EXCLUDED.blocked_until)
                    """, new { Source, blockedUntil = clock.GetUtcNow() + error.RetryAfter }));
                throw;
            }
        }
        finally
        {
            if (connection.State == ConnectionState.Open)
                await connection.ExecuteAsync(new CommandDefinition(
                    "SELECT pg_advisory_unlock(hashtextextended(@Source, 0))", new { Source }));
        }
    }

    internal static async Task RecheckAsync(NpgsqlDataSource dataSource, string origin, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await RecheckAsync(connection, origin, token, transaction);
        await transaction.CommitAsync(token);
    }

    private static async Task RecheckAsync(NpgsqlConnection connection, string origin, CancellationToken token,
        NpgsqlTransaction transaction)
    {
        await connection.ExecuteAsync(new CommandDefinition("SELECT knowledge.recheck_provider_links(@origin)",
            new { origin }, transaction, cancellationToken: token));
        await IdentityProjection.RecheckDocumentaryLinksAsync(connection, transaction, ProjectionChange.Anchors,
            origin == "rebuild_repair" ? origin : "deferred_recheck", token);
    }

    private async Task<int> CollectIndexAsync(NpgsqlConnection connection, int limit, int batches, string origin,
        CancellationToken token)
    {
        var observedAt = clock.GetUtcNow().UtcDateTime;
        var index = await provider.ReadListAsync(token);
        var indexId = await StoreIndexAsync(connection, index, observedAt, origin, token);
        if (indexId is null)
            return 0;

        var references = index.References.ToDictionary(reference => reference.Id, StringComparer.Ordinal);
        var checkedCount = 0;
        var attempts = 0;
        for (var batch = 0; batch < batches; batch++)
        {
            var pending = await PendingAsync(connection, indexId.Value, limit, token);
            foreach (var check in pending)
            {
                if (attempts > 0)
                    await Task.Delay(RequestInterval, clock, token);

                var reference = references[check.Id];
                attempts++;
                var result = await ReadProofAsync(reference, token);
                var outcome = await StoreCheckAsync(connection, index.Document, indexId.Value, check, reference, result,
                    origin, token);
                if (result.Failure is not null)
                    ExceptionDispatchInfo.Throw(result.Failure);
                if (outcome is null)
                    return checkedCount;
                if (outcome == "checked")
                    checkedCount++;
            }

            if (pending.Length < limit)
                break;
        }

        var backlog = await connection.QuerySingleAsync<(long Ready, long Oldest)>(new CommandDefinition("""
            SELECT count(*), coalesce(extract(epoch FROM statement_timestamp() - min(coalesce(next_check_at, active_since))), 0)::bigint
            FROM ingestion.active_hatvp_parliament_reference
            WHERE (checked_at IS NULL OR checked_at < active_since OR next_check_at <= statement_timestamp())
              AND EXISTS (SELECT FROM ingestion.current_hatvp_parliament_export)
              AND actor_key IN (SELECT actor_key FROM read_model.hatvp_parliament_actor_proof)
            """, cancellationToken: token));
        var tag = new KeyValuePair<string, object?>("source", Source);
        Telemetry.EnrichmentBacklog.Record(backlog.Ready, tag);
        Telemetry.EnrichmentBacklogAge.Record(Math.Max(0, backlog.Oldest), tag);
        logger.LogInformation(
            "Références parlementaires HATVP. {References} références, {Attempts} téléchargements, {Checked} XML vérifiés.",
            references.Count, attempts, checkedCount);
        return checkedCount;
    }

    private static async Task<long?> StoreIndexAsync(NpgsqlConnection connection, HatvpParliamentReferenceList index,
        DateTime observedAt, string origin, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token);
        var previous = await LockIndexAsync(connection, transaction, token);
        if (previous is not null && previous.ObservedAt >= observedAt)
            return null;

        var document = index.Document;
        if (await DocumentWithdrawnAsync(connection, transaction, [document.Id, document.Sha256, document.Url], token))
            return null;
        if (index.References.Count < MinimumCatalogueReferences)
            throw new InvalidDataException("L’index HATVP contient trop peu de références parlementaires.");

        // Re-evaluate the membership of unchanged CSV bytes when stricter parsing rules are introduced.
        await SetProofInputOriginAsync(connection, transaction, origin, token);
        var indexId = await StoreDocumentAsync(connection, transaction, document.Id, $"{document.Filename}:v{IndexMappingVersion}", document,
            document.Title, document.Url, ParseTime(document.CollectedAt), document.Sha256, origin, token);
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
                """, new
            {
                previousId = previous.DocumentId,
                count = references.Count,
                actors,
                dossiers,
                minimum = MinimumCatalogueContinuityPercent
            }, transaction, cancellationToken: token)))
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
                indexId,
                observedAt,
                previousId = previous?.DocumentId,
                ids = references.Select(reference => reference.Id).ToArray(),
                actors,
                dossiers,
                filenames = references.Select(reference => reference.XmlFilename).ToArray(),
                locators = references.Select(reference => reference.Locator).ToArray()
            }, transaction, cancellationToken: token));
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.hatvp_parliament_index (source, document_id, observed_at) VALUES (@Source, @indexId, @observedAt)
            ON CONFLICT (source) DO UPDATE SET document_id = EXCLUDED.document_id, observed_at = EXCLUDED.observed_at
            """, new { Source, indexId, observedAt }, transaction, cancellationToken: token));
        // A new CSV can retire or reassign a reference before any XML is due.
        await RecheckAsync(connection, origin, token, transaction);
        await transaction.CommitAsync(token);
        return indexId;
    }

    private static async Task<PendingCheck[]> PendingAsync(NpgsqlConnection connection, long indexId, int limit,
        CancellationToken token)
    {
        var pending = await connection.QueryAsync<PendingCheck>(new CommandDefinition("""
            WITH actors AS MATERIALIZED (
                SELECT actor.actor_key, bool_or(priority.normalized_name IS NOT NULL) AS priority
                FROM read_model.hatvp_parliament_actor_proof AS actor
                LEFT JOIN read_model.parliament_proof_priority AS priority USING (normalized_name)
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
                WHERE reference.last_index_id = @indexId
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
        return pending.ToArray();
    }

    private static async Task<string?> StoreCheckAsync(NpgsqlConnection connection, SourceDocument index, long indexId,
        PendingCheck check, HatvpParliamentReference reference, ProofCheck result, string origin, CancellationToken token)
    {
        await using var transaction = await connection.BeginTransactionAsync(token);
        var current = await LockIndexAsync(connection, transaction, token);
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

        await SetProofInputOriginAsync(connection, transaction, origin, token);
        long? xmlId = null;
        var outcome = result.Outcome;
        if (result.Proof is { } proof)
        {
            var tupleId = proof.Uuid.ToString("D");
            var version = proof.DeclarationVersion;
            var xmlKey = XmlPrefix + proof.Sha256;
            var url = "https://www.hatvp.fr/livraison/dossiers/" + Uri.EscapeDataString(reference.XmlFilename);
            string[] withdrawnKeys =
            [
                xmlKey, proof.Sha256, url,
                $"hatvp:parliament-references:{reference.XmlFilename}:{proof.Sha256}",
                tupleId,
                $"hatvp:parliament-tuple:{tupleId}:{version}"
            ];
            if (await DocumentWithdrawnAsync(connection, transaction, withdrawnKeys, token))
            {
                outcome = "withdrawn";
            }
            else
            {
                xmlId = await StoreDocumentAsync(connection, transaction, xmlKey, reference.Id, index,
                    "Déclaration d’intérêts parlementaire", url, ParseTime(proof.CollectedAt), proof.Sha256, origin, token);
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO ingestion.hatvp_parliament_xml_proof (reference_id, document_id, declaration_id, declaration_version)
                    VALUES (@Id, @xmlId, @tupleId, @version) ON CONFLICT (reference_id, document_id) DO NOTHING
                    """, new { check.Id, xmlId, tupleId, version }, transaction, cancellationToken: token));
            }
        }

        // An incomplete download cannot disprove the archived XML or extend its original expiry.
        var updated = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE ingestion.hatvp_parliament_reference AS reference
            SET check_revision = check_revision + 1, checked_at = statement_timestamp(),
                next_check_at = statement_timestamp() + @Delay, outcome = @outcome,
                checked_export_batch_id = @ExportBatchId,
                checked_export_matched = EXISTS (
                    SELECT FROM ingestion.hatvp_parliament_xml_proof AS proof
                    JOIN ingestion.declaration_observation AS filing ON (filing.batch_id, filing.provider_id, filing.provider_version)
                        = (@ExportBatchId, proof.declaration_id, proof.declaration_version)
                    WHERE proof.reference_id = reference.id AND proof.document_id =
                        CASE WHEN @outcome IN ('transient', 'invalid', 'missing') THEN reference.xml_document_id ELSE @xmlId END
                ),
                xml_document_id = CASE WHEN @outcome IN ('transient', 'invalid', 'missing') THEN xml_document_id ELSE @xmlId END,
                proved_at = CASE WHEN @outcome IN ('transient', 'invalid', 'missing') THEN proved_at WHEN @xmlId IS NOT NULL THEN statement_timestamp() END,
                valid_until = CASE WHEN @outcome IN ('transient', 'invalid', 'missing') THEN valid_until
                    WHEN @xmlId IS NOT NULL THEN statement_timestamp() + interval '45 days' END
            WHERE id = @Id AND check_revision = @Revision AND active_since = @ActiveSince
            """, new { check.Id, check.Revision, check.ActiveSince, check.ExportBatchId, outcome, result.Delay, xmlId },
            transaction, cancellationToken: token));
        if (updated != 1)
            return null;

        if (result.Proof is not null || outcome == "withdrawn")
            await RecheckAsync(connection, origin, token, transaction);
        await transaction.CommitAsync(token);
        return outcome;
    }

    private async Task<ProofCheck> ReadProofAsync(HatvpParliamentReference reference, CancellationToken token)
    {
        try
        {
            var proof = await provider.ReadProofAsync(reference, token, signalWithdrawal: true);
            return proof is null ? new("missing", TimeSpan.FromDays(7)) : new("checked", TimeSpan.FromDays(30), proof);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Gone)
        {
            return new("withdrawn", TimeSpan.FromDays(7));
        }
        catch (InvalidDataException)
        {
            return new("invalid", TimeSpan.FromDays(7));
        }
        catch (Exception exception) when (exception is HttpRequestException
        { StatusCode: null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError }
            or IOException or TimeoutException)
        {
            // Preserve a previously verified XML and leave this reference due for the next run.
            return new("transient", TimeSpan.FromSeconds(1), Failure: exception);
        }
    }

    private static async Task<IndexState?> LockIndexAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        // Serialize with the export and withdrawals before reading the current edition.
        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT 1 FROM ingestion.source WHERE key = 'hatvp' FOR SHARE;
            SELECT 1 FROM ingestion.source WHERE key = @Source FOR NO KEY UPDATE
            """, new { Source }, transaction, cancellationToken: token));
        return await connection.QuerySingleOrDefaultAsync<IndexState>(new CommandDefinition("""
            SELECT document_id AS "DocumentId", observed_at AS "ObservedAt"
            FROM ingestion.hatvp_parliament_index WHERE source = @Source
            """, new { Source }, transaction, cancellationToken: token));
    }

    private static Task SetProofInputOriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string origin, CancellationToken token) => connection.ExecuteAsync(new CommandDefinition(
        "SELECT set_config('demotrack.hatvp_proof_input_origin', @origin, true)",
        new { origin }, transaction, cancellationToken: token));

    private static Task<bool> DocumentWithdrawnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] keys, CancellationToken token) => connection.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.withdrawal WHERE source IN (@Source, 'hatvp') AND scope = 'document' AND external_id = ANY(@keys)
            )
            """, new { Source, keys }, transaction, cancellationToken: token));

    private static Task<long> StoreDocumentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string key, string version, SourceDocument provenance, string title, string url, DateTime collectedAt, string sha256,
        string origin, CancellationToken token) => connection.QuerySingleAsync<long>(new CommandDefinition("""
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
            Source,
            key,
            version,
            provenance.Producer,
            title,
            url,
            provenance.License,
            collectedAt,
            sha256,
            introductionOrigin = origin
        }, transaction, cancellationToken: token));

    private static DateTime ParseTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).UtcDateTime;

    private sealed record IndexState(long DocumentId, DateTime ObservedAt);
    private sealed record PendingCheck(string Id, long Revision, DateTime ActiveSince, Guid ExportBatchId);
    private sealed record ProofCheck(string Outcome, TimeSpan Delay, HatvpParliamentDeclarationProof? Proof = null,
        Exception? Failure = null);
}
