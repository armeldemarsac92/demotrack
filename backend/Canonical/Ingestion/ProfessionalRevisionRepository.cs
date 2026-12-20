using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal static class ProfessionalRevisionRepository
{
    internal sealed record Statement(long ObservationId, Guid BatchId, string RoleKey, string PersonKey,
        string Holder, string Title, string Organization, long DocumentId, string Sha256, string InputSha256,
        string Json, bool HasPredecessor)
    {
        internal DocumentApproval Approval => new(DocumentId, Sha256, InputSha256);
        internal PriorPosition Role => new(ObservationId, RoleKey, Title, Organization, null, null, DocumentId, Sha256, InputSha256);
    }

    internal static async Task<HashSet<string>> PendingAsync(NpgsqlConnection db, NpgsqlTransaction? tx, string publicationKey,
        CancellationToken token) => (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT DISTINCT unnest(work.pending_holders)
            FROM knowledge.pending_publication_review work
            WHERE work.publication_key = @publicationKey
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = work.input_id)
            """, new { publicationKey }, tx, cancellationToken: token))).ToHashSet(StringComparer.Ordinal);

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
                EXISTS (SELECT FROM ingestion.position_revision WHERE observation_id = role.observation_id) AS "HasPredecessor"
            FROM editions e
            JOIN ingestion.available_document_reading d ON d.id = e.input_id AND d.source = @source
            JOIN ingestion.position_observation role ON role.batch_id = e.batch_id
            JOIN ingestion.person_observation person ON (person.batch_id,person.source_entity_id) = (role.batch_id,role.person_key)
            JOIN ingestion.organization_observation org ON (org.batch_id,org.source_entity_id) = (role.batch_id,role.organization_key)
            JOIN ingestion.observation_document l ON (l.observation_id,l.document_id) = (role.observation_id,d.id)
            CROSS JOIN LATERAL (
                SELECT external_id FROM ingestion.public_observation WHERE id = role.observation_id OFFSET 0
            ) proof
            WHERE EXISTS (SELECT FROM editions WHERE input_id <> e.input_id)
              AND NOT EXISTS (SELECT FROM ingestion.revised_position WHERE observation_id = role.observation_id)
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = person.observation_id OFFSET 0)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = org.observation_id OFFSET 0)
            ORDER BY d.sha256 COLLATE "C",proof.external_id COLLATE "C"
            """, new { source, publicationKey }, tx, cancellationToken: token))).ToArray();

    internal static Task RetireAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] previous, Guid[] batches,
        CancellationToken token) => db.ExecuteAsync(new CommandDefinition("""
            DELETE FROM read_model.graph_edge WHERE fact_kind = 'position' AND observation_id = ANY(@previous);
            DELETE FROM read_model.projected_position WHERE observation_id = ANY(@previous);
            SELECT knowledge.reconcile_mandates(@batches);
            """, new { previous, batches }, tx, cancellationToken: token));
}
