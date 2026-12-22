using Dapper;
using Demotrack.Canonical.Knowledge;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class ProfessionalRevisionRepository
{
    internal sealed record Statement(long ObservationId, Guid BatchId, string RoleKey, string PersonKey,
        string Holder, string Title, string Organization, long DocumentId, string Sha256, string InputSha256,
        string Json, long? RelationId, long? PreviousId, bool Suspended)
    {
        internal DocumentApproval Approval => new(DocumentId, Sha256, InputSha256);
        internal PriorPosition Role => new(ObservationId, RoleKey, Title, Organization, null, null, DocumentId, Sha256, InputSha256);
    }

    internal sealed record PendingEdition(string GrantId, string Sha256, string Authorization, string Destination, Array? Holders);

    // Include captures that predate the first admission receipt, including upgrades
    // from whole-edition receipts. Only authorization metadata leaves this query.
    internal static Task<IEnumerable<PendingEdition>> PendingAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        long member, CancellationToken token) => db.QueryAsync<PendingEdition>(new CommandDefinition("""
            SELECT d.analysis_input->>'GrantId' AS "GrantId", d.sha256 AS "Sha256",
                   d.analysis_input->>'Authorization' AS "Authorization", d.analysis_input->>'Destination' AS "Destination",
                   work.pending_holders AS "Holders"
            FROM ingestion.document anchor
            JOIN ingestion.document d ON d.source = anchor.source
              AND coalesce(d.analysis_input->>'PublicationKey',d.external_id) =
                  coalesce(anchor.analysis_input->>'PublicationKey',anchor.external_id)
              AND d.published_on IS NOT DISTINCT FROM anchor.published_on
            JOIN knowledge.enrichment_request request
              ON request.kind = 'document-admission' AND request.request_key = d.id::text
            LEFT JOIN knowledge.publication_review work ON work.input_id = d.id
            WHERE anchor.id = @member AND d.analysis_input->'PublisherIdentity' = 'false'::jsonb
              AND (cardinality(work.pending_holders) > 0 OR work.input_id IS NULL
                   AND request.outcome IS DISTINCT FROM 'no-anchored-fact'
                   AND request.outcome IS DISTINCT FROM 'unverified'
                   AND NOT EXISTS (SELECT FROM ingestion.professional_publication_receipt WHERE input_id = d.id))
              AND EXISTS (SELECT FROM ingestion.available_document_reading WHERE id = d.id)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
            """, new { member }, tx, cancellationToken: token));

    // Only the independently admitted roles of this publication are comparable.
    // Order by the pieces themselves, never by the arrival, receipt or batch number.
    internal static async Task<Statement[]> StatementsAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        string source, string publicationKey, CancellationToken token) =>
        (await db.QueryAsync<Statement>(new CommandDefinition("""
            WITH editions AS MATERIALIZED (
                SELECT batch_id, input_id FROM ingestion.professional_publication_receipt
                WHERE publication_key = @publicationKey
            )
            SELECT role.observation_id AS "ObservationId", role.batch_id AS "BatchId", proof.external_id AS "RoleKey",
                role.person_key AS "PersonKey", person.given_name || ' ' || person.family_name AS "Holder",
                role.title AS "Title", org.display_name AS "Organization", d.id AS "DocumentId",
                d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256", d.analysis_input::text AS "Json",
                revision.relation_id AS "RelationId", decision.previous_id AS "PreviousId",
                revision.suspended_at IS NOT NULL AS "Suspended"
            FROM editions e
            JOIN ingestion.available_document_reading d ON d.id = e.input_id AND d.source = @source
            JOIN ingestion.position_observation role ON role.batch_id = e.batch_id
            LEFT JOIN ingestion.position_revision revision ON revision.observation_id = role.observation_id
            LEFT JOIN knowledge.position_relation decision ON decision.id = revision.relation_id
            JOIN ingestion.person_observation person ON (person.batch_id,person.source_entity_id) = (role.batch_id,role.person_key)
            JOIN ingestion.organization_observation org ON (org.batch_id,org.source_entity_id) = (role.batch_id,role.organization_key)
            JOIN ingestion.observation_document l ON (l.observation_id,l.document_id) = (role.observation_id,d.id)
            CROSS JOIN LATERAL (
                SELECT external_id FROM ingestion.public_observation WHERE id = role.observation_id OFFSET 0
            ) proof
            WHERE EXISTS (SELECT FROM editions WHERE input_id <> e.input_id)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = person.observation_id OFFSET 0)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = org.observation_id OFFSET 0)
            ORDER BY d.sha256 COLLATE "C",proof.external_id COLLATE "C"
            """, new { source, publicationKey }, tx, cancellationToken: token))).ToArray();

    internal static Task ArchiveAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] replacements, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            WITH former AS (
                DELETE FROM ingestion.position_revision WHERE observation_id = ANY(@replacements)
                RETURNING observation_id, relation_id
            )
            INSERT INTO knowledge.position_revision_history(observation_id,relation_id)
            SELECT observation_id, relation_id FROM former
            """, new { replacements }, tx, cancellationToken: token));

    // A formerly competing target may be gone. Schedule the remaining admitted
    // editions. Their own grants and cached answers are checked by normal admission.
    internal static Task ReopenAsync(NpgsqlConnection db, NpgsqlTransaction tx, string source, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            WITH affected AS MATERIALIZED (
                SELECT DISTINCT r.publication_key, r.input_id
                FROM ingestion.withdrawal w
                JOIN ingestion.batch b ON b.source = w.source
                JOIN ingestion.professional_publication_receipt r ON r.batch_id = b.id
                WHERE w.source = @source AND w.changed_in = pg_current_xact_id_if_assigned()
                  AND (w.scope = 'document' AND EXISTS (
                          SELECT FROM ingestion.document d WHERE d.id IN (r.input_id, r.publisher_id)
                            AND w.external_id = ANY(d.withdrawal_keys))
                    OR w.scope = 'observation' AND EXISTS (
                          SELECT FROM ingestion.observation o WHERE o.batch_id = b.id
                            AND w.external_id IN (o.external_id, o.source_record_id)))
            )
            UPDATE knowledge.enrichment_request target SET next_attempt_at = statement_timestamp()
            FROM affected a JOIN ingestion.professional_publication_receipt r USING (publication_key)
            WHERE r.input_id <> a.input_id
              AND target.kind = 'document-admission' AND target.request_key = r.input_id::text
              AND target.admission_event_id IS NOT NULL AND target.next_attempt_at IS NULL
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document d WHERE d.id = r.input_id)
            """, new { source }, tx, cancellationToken: token));

    internal static async Task RetireAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] previous, Guid[] batches,
        CancellationToken token)
    {
        await db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM read_model.graph_edge WHERE fact_kind = 'position' AND observation_id = ANY(@previous);
            DELETE FROM read_model.projected_position WHERE observation_id = ANY(@previous);
            """, new { previous }, tx, cancellationToken: token));
        await IdentityProjection.ReconcileMandatesAsync(db, tx, batches, null, null, token);
    }
}
