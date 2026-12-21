using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class IdentityProofRequests(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal sealed record Appointment(Guid ClaimantId, int Attempts);
    internal sealed class Citation
    {
        public long RequestId { get; init; }
        public string? Source { get; init; }
        public required string Scope { get; init; }
        public Guid? CaptureId { get; init; }
        public Guid[] Peers { get; init; } = [];
    }

    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    // Queue in the same transaction as the publication or withdrawal.
    // Replayed events cannot reset work that is already due.
    internal async Task RegisterAppointmentsAsync(ProjectionChange change)
    {
        var withdrawn = change.Scope is null ? [] : (await db.QueryAsync<long>(Command("""
            WITH inputs AS NOT MATERIALIZED (
                SELECT id AS observation_id, batch_id FROM ingestion.observation
            ),
            """ + "\n" + ProjectionChange.ChangedObservations + "\n" + """
            SELECT DISTINCT id FROM changed
            """, change))).ToArray();
        await db.ExecuteAsync(Command("""
            WITH owners AS (
                SELECT dependency.claimant_id
                FROM knowledge.appointment_review_dependency dependency
                JOIN ingestion.observation piece ON piece.id = dependency.observation_id
                WHERE piece.batch_id = ANY(@Batches) OR piece.id = ANY(@withdrawn)
                UNION
                SELECT claimant_id FROM knowledge.identity_candidate
                WHERE method = 'nominal_document' AND changed_in = pg_current_xact_id_if_assigned()
                UNION
                SELECT claim.claimant_id FROM knowledge.appointment_claim_reference claim
                JOIN knowledge.appointment_reference act USING (reference_id)
                WHERE act.batch_id = ANY(@Batches) OR act.observation_id = ANY(@withdrawn)
            )
            INSERT INTO knowledge.nominal_evidence_recheck AS prior (claimant_id)
            SELECT claimant_id FROM owners ORDER BY claimant_id
            ON CONFLICT (claimant_id) DO UPDATE SET attempts = 0, completed_at = NULL, failed_at = NULL,
                next_attempt_at = statement_timestamp()
            WHERE prior.completed_at IS NOT NULL OR prior.failed_at IS NOT NULL OR prior.next_attempt_at > statement_timestamp();
            """, new { change.Batches, withdrawn }));
    }

    internal Task RegisterCitationsAsync(long[] observations) => db.ExecuteAsync(Command("""
        SELECT knowledge.request_citation_review(source, scope, capture_id, '{}')
        FROM (
            SELECT DISTINCT publication.source, publication.scope, publication.capture_id
            FROM knowledge.citation_review_batch publication
            JOIN ingestion.named_act act USING (batch_id)
            WHERE act.observation_id = ANY(@observations) AND cardinality(act.cited_acts) > 0
            ORDER BY publication.source, publication.scope, publication.capture_id
        ) editions
        """, new { observations }));

    internal async Task<Guid[]> AppointmentsAsync()
    {
        var due = (await db.QueryAsync<Appointment>(Command("""
            SELECT claimant_id AS "ClaimantId", attempts AS "Attempts"
            FROM knowledge.nominal_evidence_recheck
            WHERE completed_at IS NULL AND failed_at IS NULL AND next_attempt_at <= statement_timestamp()
            ORDER BY next_attempt_at, claimant_id LIMIT 16 FOR UPDATE SKIP LOCKED
            """))).AsList();

        // On retry isolate failures so that one person's proof cannot
        // exhaust the attempts of the other people in the same page.
        return due.Count > 0 && due[0].Attempts != 0
            ? [due[0].ClaimantId]
            : due.TakeWhile(item => item.Attempts == 0).Select(item => item.ClaimantId).ToArray();
    }

    internal Task<Citation?> CitationAsync() => db.QuerySingleOrDefaultAsync<Citation>(Command("""
        SELECT request_id AS "RequestId", source AS "Source", scope AS "Scope",
               capture_id AS "CaptureId", changed_peers AS "Peers"
        FROM knowledge.named_document_citation_recheck
        WHERE source IS NOT NULL AND failed_at IS NULL AND next_attempt_at <= statement_timestamp()
        ORDER BY next_attempt_at, source, scope, capture_id LIMIT 1 FOR UPDATE SKIP LOCKED
        """));

    internal async Task<Guid[]> CitationBatchesAsync(Citation request) =>
        (await db.QueryAsync<Guid>(Command("""
            SELECT batch_id FROM knowledge.citation_review_batch
            WHERE (source, scope) = (@Source, @Scope) AND capture_id IS NOT DISTINCT FROM @CaptureId
            """, request))).ToArray();

    // When the latest accepted edition is waiting for its projection, also
    // consider its predecessors. The replacement can omit an entire proof.
    internal async Task<Guid[]> PendingEditionsAsync() =>
        (await db.QueryAsync<Guid>(Command("""
            WITH pending AS (
                SELECT b.source, b.publication_scope FROM events.event_journal event
                JOIN ingestion.batch b ON b.id = event.import_id
                WHERE NOT EXISTS (SELECT FROM events.consumer_receipts receipt
                                  WHERE receipt.event_id = event.event_id AND receipt.consumer_name = @ConsumerName)
                  AND NOT EXISTS (SELECT FROM ingestion.batch newer
                                  WHERE (newer.source, newer.publication_scope) = (b.source, b.publication_scope)
                                    AND newer.revision > b.revision)
            )
            SELECT b.id FROM pending p JOIN ingestion.batch b USING (source, publication_scope)
            """, new { IdentityProjection.ConsumerName }))).ToArray();

    // A holder can be present in a newly accepted edition before the identity
    // projection knows that observation, or only in an omitted predecessor.
    internal const string PendingHolders = """
        SELECT i.id FROM ingestion.person_observation p
        JOIN ingestion.batch b ON b.id = p.batch_id
        JOIN knowledge.identity i ON (i.source, i.kind, i.source_entity_id) = (b.source, 'person', p.source_entity_id)
        WHERE p.batch_id = ANY(@pending) AND i.id = ANY(@AffectedHolders)
        UNION
        SELECT e.entity_id FROM knowledge.identity_evidence e
        JOIN ingestion.observation o ON o.id = e.observation_id
        WHERE o.batch_id = ANY(@pending) AND e.entity_id = ANY(@AffectedHolders)
        """;

    internal async Task<Guid[]> PendingOwnersAsync(Guid[] owners)
    {
        var pending = await PendingEditionsAsync();
        if (pending.Length == 0)
            return [];

        return (await db.QueryAsync<Guid>(Command("""
            WITH pieces AS MATERIALIZED (
                SELECT id FROM ingestion.observation WHERE batch_id = ANY(@pending)
            )
            """ + "\n" + PendingHolders + "\n" + """
            UNION
            SELECT dep.claimant_id FROM knowledge.appointment_review_dependency dep
            JOIN pieces ON pieces.id = dep.observation_id WHERE dep.claimant_id = ANY(@owners)
            UNION
            SELECT role.person_id FROM knowledge.position role
            JOIN ingestion.assignment_proof own USING (observation_id)
            JOIN (
                SELECT proof.office FROM ingestion.assignment_proof proof
                JOIN pieces ON pieces.id = proof.observation_id
                UNION
                SELECT proof.office FROM knowledge.attachment_claim attachment
                JOIN ingestion.assignment_proof proof ON proof.observation_id = attachment.claim
                WHERE attachment.batch_id = ANY(@pending)
            ) incoming ON incoming.office = own.office
            WHERE role.person_id = ANY(@owners)
            UNION
            SELECT claim.claimant_id FROM knowledge.appointment_claim_reference claim
            JOIN knowledge.appointment_reference act USING (reference_id)
            JOIN pieces ON pieces.id = act.observation_id WHERE claim.claimant_id = ANY(@owners)
            UNION
            SELECT claim.claimant_id FROM knowledge.registered_appointment_claim claim
            JOIN ingestion.nominal_decision_observation d ON d.effective_on = claim.starts_on
            JOIN ingestion.person_observation holder ON (holder.batch_id, holder.source_entity_id) = (d.batch_id, d.person_key)
            JOIN pieces ON pieces.id = d.observation_id
            WHERE claim.claimant_id = ANY(@owners) AND holder.normalized_name = claim.normalized_name
            """, new { pending, owners, AffectedHolders = owners }))).ToArray();
    }

    internal Task DeferAsync(Guid[] owners, Citation? citation)
    {
        const string delay = "SET next_attempt_at = statement_timestamp() + interval '10 seconds'";
        return citation is null
            ? db.ExecuteAsync(Command("UPDATE knowledge.nominal_evidence_recheck " + delay +
                " WHERE claimant_id = ANY(@owners)", new { owners }))
            : db.ExecuteAsync(Command("UPDATE knowledge.named_document_citation_recheck " + delay +
                " WHERE request_id = @RequestId", citation));
    }

    internal Task DeferMissingAsync(Citation citation) => db.ExecuteAsync(Command("""
        UPDATE knowledge.named_document_citation_recheck
        SET next_attempt_at = statement_timestamp() + interval '1 day' WHERE request_id = @RequestId
        """, citation));

    // Waiting for a typed supporting document is not a technical failure.
    internal Task SettleAsync(Guid[] claimants, Guid[] waiting) => db.ExecuteAsync(Command("""
        UPDATE knowledge.nominal_evidence_recheck
        SET attempts = attempts + 1, completed_at = statement_timestamp()
        WHERE claimant_id = ANY(@claimants) AND claimant_id <> ALL(@waiting);
        UPDATE knowledge.nominal_evidence_recheck
        SET attempts = 0, next_attempt_at = statement_timestamp() + interval '1 day'
        WHERE claimant_id = ANY(@waiting)
        """, new { claimants, waiting }));

    internal Task TakeAsync(Citation request) => db.ExecuteAsync(Command(
        "DELETE FROM knowledge.named_document_citation_recheck WHERE request_id = @RequestId", request));

    internal Task<int> FailAsync(Guid[] claimants, Citation? citation)
    {
        var update = citation is null
            ? "UPDATE knowledge.nominal_evidence_recheck"
            : "UPDATE knowledge.named_document_citation_recheck";
        var condition = citation is null ? "claimant_id = ANY(@claimants)" : "request_id = @requestId";
        return db.ExecuteAsync(Command($"""
            {update}
            SET attempts = attempts + 1,
                next_attempt_at = CASE attempts WHEN 0 THEN statement_timestamp() + interval '1 minute'
                                              WHEN 1 THEN statement_timestamp() + interval '5 minutes'
                                              ELSE next_attempt_at END,
                failed_at = CASE WHEN attempts >= 2 THEN statement_timestamp() END
            WHERE {condition}
            """, new { claimants, requestId = citation?.RequestId }));
    }
}
