using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Ingestion;

internal sealed record PriorPosition(long ObservationId, string RoleKey, string Title, string Organization,
    string? Start, string? End, long DocumentId, string Sha256, string InputSha256)
{
    internal DocumentApproval Approval => new(DocumentId, Sha256, InputSha256);
}

internal sealed record PositionRelationDecision(long DocumentId, long? PreviousId, int? Candidate, int? Proposal,
    Guid? FirstAttempt, Guid? SecondAttempt, string? Verdict, string? Reason, string[] ChangedFields);

internal static class PositionRelationRepository
{
    // Start just before this collection, even when the edition itself has
    // already published independent exercises or some of its corrections.
    // Every replay must compare the same episodes, regardless of delivery.
    internal static async Task<PriorPosition[]> ReadAsync(NpgsqlConnection db, string source, string personKey,
        string holder, DocumentApproval current, CancellationToken token) =>
        (await db.QueryAsync<PriorPosition>(new CommandDefinition("""
            WITH latest AS (
                SELECT b.id FROM ingestion.batch b
                JOIN ingestion.document collection ON collection.id = b.document_id
                JOIN ingestion.available_document_reading current ON current.id = @DocumentId
                WHERE b.source = @source AND b.publication_scope = ''
                  AND collection.sha256 <> current.analysis_input->>'ArchiveSha256'
                ORDER BY b.revision DESC LIMIT 1
            )
            SELECT original.id AS ObservationId, original.external_id AS RoleKey, p.title, org.display_name AS Organization,
                   p.effective_from_raw AS "Start", p.effective_to_raw AS "End",
                   d.id AS DocumentId, d.sha256, d.input_sha256 AS InputSha256
            FROM latest
            JOIN ingestion.position_observation p ON p.batch_id = latest.id AND p.person_key = @personKey
            JOIN ingestion.public_observation visible ON visible.id = p.observation_id
            LEFT JOIN ingestion.position_history h ON h.observation_id = p.observation_id
            JOIN ingestion.public_observation original ON original.id = coalesce(h.origin_id, p.observation_id)
            JOIN ingestion.person_observation name ON (name.batch_id, name.source_entity_id) = (original.batch_id, p.person_key)
            JOIN ingestion.organization_observation org ON (org.batch_id, org.source_entity_id) = (original.batch_id, p.organization_key)
            JOIN ingestion.biography_approval a ON a.observation_id = original.id
            JOIN ingestion.observation_document l ON l.observation_id = original.id
            JOIN ingestion.available_document_reading d ON d.id = l.document_id AND d.source = @source
            WHERE (name.given_name || ' ' || name.family_name) = @holder
              AND d.sha256 <> @Sha256 AND p.temporal_status <> 'planned' AND NOT p.temporal_conflict
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = name.observation_id)
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = org.observation_id)
            ORDER BY p.effective_from, p.effective_to, original.external_id COLLATE "C"
            LIMIT 21
            """, new { source, personKey, holder, current.DocumentId, current.Sha256 }, cancellationToken: token))).ToArray();

    // A changed reading or a withdrawal can resolve a pending decision even
    // if the input bytes and manual exceptions have not changed.
    internal static async Task<string> PublicationFingerprintAsync(NpgsqlConnection db, NpgsqlTransaction tx, long[] members,
        string configurationFingerprint, CancellationToken token)
    {
        var inputs = await db.ExecuteScalarAsync<string>(new CommandDefinition("""
            WITH dependencies AS (
                SELECT DISTINCT previous_id AS id FROM knowledge.position_relation
                WHERE document_id = ANY(@members) AND reason IS NOT NULL AND previous_id IS NOT NULL
            ), evidence AS (
                SELECT 'p' || id AS key, EXISTS (SELECT FROM ingestion.public_observation o WHERE o.id = d.id OFFSET 0)::text AS value
                FROM dependencies d
                UNION
                SELECT 'a' || a.id, encode(sha256(convert_to(a.anchored_facts::text, 'UTF8')), 'hex')
                FROM knowledge.document_analysis_binding b
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                WHERE b.input_document_id = ANY(@members) AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
                  AND a.contract_version = 'position-relations-v1' AND a.status = 'response_received'
            )
            SELECT string_agg(key || value, ',' ORDER BY key) FROM evidence
            """, new { members }, tx, cancellationToken: token));
        return inputs is null ? configurationFingerprint : DocumentExtraction.Digest(configurationFingerprint + ":" + inputs);
    }

    internal static Task<long> RecordAsync(NpgsqlConnection db, NpgsqlTransaction tx, PositionRelationDecision decision,
        CancellationToken token)
    {
        var parameters = new DynamicParameters(decision);
        parameters.Add("fingerprint", DocumentExtraction.Digest(System.Text.Json.JsonSerializer.Serialize(decision)));
        return db.QuerySingleAsync<long>(new CommandDefinition("""
            WITH added AS (
                INSERT INTO knowledge.position_relation(document_id, previous_id, candidate, proposal,
                    first_attempt, second_attempt, verdict, reason, changed_fields, fingerprint)
                VALUES (@DocumentId, @PreviousId, @Candidate, @Proposal, @FirstAttempt, @SecondAttempt, @Verdict, @Reason,
                    @ChangedFields, @fingerprint)
                ON CONFLICT (fingerprint) DO NOTHING
                RETURNING id
            )
            SELECT id FROM added UNION ALL SELECT id FROM knowledge.position_relation WHERE fingerprint = @fingerprint
            """, parameters, tx, cancellationToken: token));
    }

    internal static Task LinkAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid accepted, string replacement,
        long relationId, CancellationToken token) =>
        db.ExecuteAsync(new CommandDefinition("""
            WITH linked AS (
                INSERT INTO ingestion.position_revision (observation_id, relation_id)
                SELECT o.id, @relationId FROM ingestion.observation o
                WHERE o.batch_id = @accepted AND o.kind = 'position' AND o.external_id = @replacement
                RETURNING observation_id
            )
            INSERT INTO ingestion.observation_withdrawal_key(observation_id, scope, external_id, carry_forward)
            SELECT linked.observation_id, 'document', keys.key, false
            FROM linked JOIN knowledge.position_relation r ON r.id = @relationId
            JOIN ingestion.observation_document l ON l.observation_id = r.previous_id
            JOIN ingestion.document d ON d.id = l.document_id
            CROSS JOIN LATERAL (
                SELECT unnest(d.withdrawal_keys || ARRAY[d.sha256, d.url]) AS key
                UNION SELECT k.external_id FROM ingestion.observation_withdrawal_key k
                      WHERE k.observation_id = r.previous_id AND k.scope = 'document'
            ) keys
            WHERE nullif(keys.key, '') IS NOT NULL ON CONFLICT DO NOTHING
            """, new { accepted, replacement, relationId }, tx, cancellationToken: token));
}
