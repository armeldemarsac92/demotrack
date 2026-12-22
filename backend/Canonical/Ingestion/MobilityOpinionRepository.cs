using Dapper;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record MobilityReadingKey(string Id, string Sha256, string InputSha256, byte[] Fingerprint, bool Autonomous = false)
{
    public override string ToString() => nameof(MobilityReadingKey);
}

internal sealed record MobilityCatalogueEntry(long Id, long Revision, long LatestRevision, string Number, DateOnly Day, string Url, string Category,
    string Producer, string License, string Version);

internal sealed record MobilityPublication(Guid BatchId, bool SameReading, bool Due, bool Available);

internal sealed class MobilityOpinionRepository(NpgsqlDataSource dataSource)
{
    private const string Kind = HatvpMobilityOpinionEnrichment.Kind;

    internal async Task<MobilityPublication?> FindPublicationAsync(MobilityCatalogueEntry entry, MobilityReadingKey request, CancellationToken token)
    {
        var fingerprint = request.Fingerprint;
        await using var db = await dataSource.OpenConnectionAsync(token);
        return await db.QuerySingleOrDefaultAsync<MobilityPublication>(new CommandDefinition("""
            SELECT b.id AS "BatchId", coalesce(work.documentary_input = @fingerprint AND
                       EXISTS (SELECT FROM knowledge.document_analysis_binding proof
                               WHERE proof.admitted_batch_id = b.id AND proof.withdrawn_at IS NULL
                                 AND proof.mobility_release AND proof.documentary_generation = work.documentary_generation),
                       false) AS "SameReading",
                   CASE WHEN work.documentary_input = @fingerprint THEN
                       work.lease_token IS NULL AND coalesce(work.next_attempt_at, '-infinity') <= statement_timestamp()
                   ELSE coalesce(status.checked_at, '-infinity') + interval '1 day' <= statement_timestamp()
                   END AS "Due", coalesce(status.available, true) AS "Available"
            FROM ingestion.source_scope active
            JOIN knowledge.scope_projection projected USING (source, scope, revision)
            JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) =
                (active.source, active.scope, active.revision)
            JOIN ingestion.document pdf ON pdf.id = b.document_id
            LEFT JOIN knowledge.enrichment_request work ON (work.kind, work.request_key) = (active.source, active.scope)
            LEFT JOIN knowledge.document_availability status ON status.batch_id = b.id
            WHERE (active.source, active.scope, pdf.sha256, pdf.url, pdf.producer, pdf.license) =
                  (@Kind, @Id, @Sha256, @Url, @Producer, @License)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = pdf.id)
            """, new { Kind, request.Id, request.Sha256, fingerprint, entry.Url, entry.Producer, entry.License },
            cancellationToken: token));
    }

    internal async Task<bool> RecordAvailabilityAsync(MobilityCatalogueEntry entry, MobilityReadingKey request, MobilityPublication check,
        bool available, Func<bool> permitted, CancellationToken token)
    {
        var fingerprint = request.Fingerprint;
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, EthicsConnector.Source, token);
        await SnapshotStore.LockSourceAsync(db, tx, Kind, token);
        if (!permitted() || !await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            INSERT INTO knowledge.document_availability (batch_id, checked_at, available)
            SELECT b.id, statement_timestamp(), @available
            FROM ingestion.source_scope active
            JOIN ingestion.batch b ON (b.source, b.publication_scope, b.revision) =
                (active.source, active.scope, active.revision)
            JOIN ingestion.document pdf ON pdf.id = b.document_id
            WHERE b.id = @BatchId AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = pdf.id)
              AND EXISTS (SELECT FROM read_model.prevention_proof WHERE id = @CatalogueId)
              AND EXISTS (SELECT FROM ingestion.source WHERE key = @Source AND revision = @LatestRevision)
              AND (NOT @available OR @SameReading AND EXISTS (
                  SELECT FROM knowledge.enrichment_request work
                  JOIN knowledge.document_analysis_binding proof ON proof.admitted_batch_id = b.id
                      AND proof.documentary_generation = work.documentary_generation
                  WHERE (work.kind, work.request_key, work.documentary_input) = (b.source, b.publication_scope, @fingerprint)
                    AND proof.withdrawn_at IS NULL AND proof.mobility_release))
            ON CONFLICT (batch_id) DO UPDATE SET checked_at = EXCLUDED.checked_at, available = EXCLUDED.available
            RETURNING true
            """, new
        {
            EthicsConnector.Source,
            check.BatchId,
            check.SameReading,
            available,
            fingerprint,
            CatalogueId = entry.Id,
            entry.LatestRevision
        }, tx, cancellationToken: token)))
            return false;

        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request SET next_attempt_at = statement_timestamp() + interval '1 day'
            WHERE (kind, request_key, documentary_input) = (@Kind, @Id, @fingerprint) AND lease_token IS NULL
              AND @SameReading;
            """, new { Kind, request.Id, fingerprint, check.SameReading }, tx, cancellationToken: token));
        await IdentityProjection.ReconcileMandatesAsync(db, tx, [check.BatchId], null, null, token);
        var change = ProjectionChange.Publication(check.BatchId);
        await IdentityProjection.RecheckDocumentaryLinksAsync(db, tx, change, "deferred_recheck", token);
        await tx.CommitAsync(token);
        return true;
    }

    internal async Task<MobilityCatalogueEntry?> CatalogueAsync(string key, CancellationToken token)
    {
        await using var db = dataSource.CreateConnection();
        return await db.QuerySingleOrDefaultAsync<MobilityCatalogueEntry>(new CommandDefinition("""
            SELECT proof.id, batch.revision, accepted.revision AS "LatestRevision", e.opinion_number AS "Number", e.opinion_on AS "Day",
                   e.reference_url AS "Url", e.category, catalogue.producer, catalogue.license,
                   'responses:2:3:' || to_char(e.opinion_on, 'YYYY-MM-DD') AS "Version"
            FROM read_model.prevention_proof proof
            JOIN ingestion.ethics_opinion_observation e ON e.observation_id = proof.id
            JOIN ingestion.batch batch ON batch.id = e.batch_id
            JOIN ingestion.source accepted ON accepted.key = batch.source
            JOIN ingestion.document catalogue ON catalogue.id = proof.document_id
            WHERE proof.source = @Source AND proof.external_id = @key
              AND proof.assertion_kind = 'official_record' AND e.reference_url = ANY(proof.document_references)
            """, new { key, EthicsConnector.Source }, cancellationToken: token));
    }

    internal async Task<bool> AdvanceAsync(EnrichmentClaim claim, CancellationToken token)
    {
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, EthicsConnector.Source, token);
        await SnapshotStore.LockSourceAsync(db, tx, Kind, token);
        if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token))
            return false;
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request SET continuation = NULL
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
            """, new { claim.Kind, claim.RequestKey, claim.LeaseToken }, tx, cancellationToken: token));
        await tx.CommitAsync(token);
        return true;
    }

    internal async Task<bool> ScheduleAsync(MobilityCatalogueEntry entry, MobilityReadingKey request, CancellationToken token)
    {
        var fingerprint = request.Fingerprint;
        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, EthicsConnector.Source, token);
        await SnapshotStore.LockSourceAsync(db, tx, Kind, token);
        await db.ExecuteAsync(new CommandDefinition("""
            WITH live AS MATERIALIZED (
                SELECT proof.id FROM read_model.prevention_proof proof
                JOIN ingestion.source accepted ON accepted.key = proof.source
                WHERE proof.id = @Id AND accepted.revision = @Revision
            ), compatible AS MATERIALIZED (
                SELECT a.id, b.proposal_batch_id
                FROM knowledge.document_analysis_binding b
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                JOIN ingestion.ethics_opinion_observation e ON e.observation_id = b.catalogue_observation_id
                JOIN ingestion.batch previous ON previous.id = e.batch_id
                JOIN ingestion.document d ON d.id = previous.document_id
                WHERE NOT @Autonomous AND (b.kind, b.request_key, b.document_sha256, e.opinion_number, e.opinion_on,
                       e.category, e.reference_url, d.producer, d.license) =
                    (@Kind, @RequestKey, @Sha256, @Number, @Day::date, @Category, @Url, @Producer, @License)
                  AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL AND a.status = 'response_received'
                  AND (a.contract_version = @LunaContract AND a.model = @Model AND a.schema_version = '10' AND a.prompt_version = '12'
                       OR a.contract_version = 'hatvp-mobility-observations-v4-excerpt-p' || a.prompt_version || '-fields-sol'
                          AND a.prompt_version IN ('10', '11') AND a.schema_version = '9')
                  AND CASE WHEN pg_input_is_valid(a.request_json, 'jsonb')
                      THEN encode(sha256(convert_to(a.request_json::jsonb ->> 'input', 'UTF8')), 'hex') = @InputSha256
                      ELSE false END
                  AND NOT knowledge.hatvp_analysis_withdrawn(@Id, @RequestKey, @Version, @Sha256, a.id)
                ORDER BY b.documentary_generation DESC, a.id LIMIT 1
            ), scheduled AS (
                INSERT INTO knowledge.enrichment_request AS work
                    (kind, request_key, input_revision, priority, documentary_input, documentary_generation, continuation)
                SELECT @Kind, @RequestKey, @Revision, 1, @fingerprint, 1, compatible.id::text
                FROM live LEFT JOIN compatible ON true
                ON CONFLICT (kind, request_key) DO UPDATE SET input_revision = EXCLUDED.input_revision,
                    documentary_input = EXCLUDED.documentary_input, documentary_generation = work.documentary_generation + 1,
                    attempts = 0, priority = 1, next_attempt_at = statement_timestamp(), outcome = NULL,
                    continuation = EXCLUDED.continuation, lease_token = NULL, lease_expires_at = NULL,
                    analysis_budget_wait_usd = NULL, analysis_budget_wait_key = NULL
                WHERE (work.input_revision, work.documentary_input) IS DISTINCT FROM
                    (EXCLUDED.input_revision, EXCLUDED.documentary_input)
                  AND coalesce(work.lease_expires_at, '-infinity') <= statement_timestamp()
                  AND NOT EXISTS (SELECT FROM knowledge.document_analysis_attempt a
                      WHERE a.id::text = work.continuation AND a.status IN ('submission_started', 'outcome_unknown'))
                RETURNING documentary_generation
            )
            INSERT INTO knowledge.document_analysis_binding (attempt_id, catalogue_observation_id, kind, request_key,
                input_revision, documentary_generation, document_sha256, document_version, proposal_batch_id)
            SELECT compatible.id, @Id, @Kind, @RequestKey, @Revision, scheduled.documentary_generation,
                @Sha256, @Version, compatible.proposal_batch_id
            FROM scheduled CROSS JOIN compatible
            ON CONFLICT DO NOTHING;

            -- The queue clears a continuation when its documentary generation
            -- changes. Only the binding just accepted for the new generation
            -- can restore a compatible, paid response.
            UPDATE knowledge.enrichment_request AS work SET continuation = b.attempt_id::text
            FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            WHERE (work.kind, work.request_key, work.input_revision, work.documentary_generation) =
                (b.kind, b.request_key, b.input_revision, b.documentary_generation)
              AND (work.kind, work.request_key, work.input_revision, work.documentary_input) =
                  (@Kind, @RequestKey, @Revision, @fingerprint)
              AND work.lease_token IS NULL AND work.next_attempt_at <= statement_timestamp()
              AND (work.outcome IS NULL OR work.outcome IN ('document-unavailable', 'document-changed', 'transfer-pending', 'input-pending'))
              AND NOT @Autonomous AND work.continuation IS NULL AND b.withdrawn_at IS NULL
              AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
              AND a.contract_version NOT IN (@FirstContract, @AttestationContract)
              AND b.document_sha256 = @Sha256
              AND CASE WHEN pg_input_is_valid(a.request_json, 'jsonb')
                  THEN encode(sha256(convert_to(a.request_json::jsonb ->> 'input', 'UTF8')), 'hex') = @InputSha256
                  ELSE false END
            """, new
        {
            entry.Id,
            entry.Revision,
            entry.Number,
            Day = entry.Day.ToDateTime(TimeOnly.MinValue),
            entry.Category,
            entry.Url,
            entry.Producer,
            entry.License,
            entry.Version,
            Kind,
            RequestKey = request.Id,
            request.Sha256,
            request.InputSha256,
            fingerprint,
            HatvpMobilityOpinionEnrichment.LunaContract,
            LunaResponses.Model,
            request.Autonomous,
            MobilityReadingInstructions.FirstContract,
            MobilityReadingInstructions.AttestationContract
        }, tx, cancellationToken: token));
        var current = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM knowledge.enrichment_request WHERE (kind, request_key, input_revision, documentary_input) =
                (@Kind, @Id, @Revision, @fingerprint)) AND EXISTS (
                    SELECT FROM ingestion.source WHERE key = @Source AND revision = @Revision)
            """, new { Kind, request.Id, entry.Revision, fingerprint, EthicsConnector.Source }, tx, cancellationToken: token));
        await tx.CommitAsync(token);
        return current;
    }
}
