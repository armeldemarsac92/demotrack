using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Some older receipts release individual positions but do not authorize
// republication of the batch. Restore their projections from the exact three
// observations. Reconciliation and the public proof checks still run normally.
internal sealed class PositionProofRecovery(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal async Task<bool> RepairAsync(string source)
    {
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);

        var proofs = (await db.QueryAsync<(long Position, long Holder, long Employer)>(Command("""
            SELECT receipt.mention_id, receipt.holder_id, receipt.employer_id
            FROM knowledge.current_hearing_affiliation_receipt current
            JOIN knowledge.hearing_affiliation_receipt receipt USING (mention_id)
            JOIN ingestion.observation role ON role.id = receipt.mention_id
            JOIN ingestion.batch b ON b.id = role.batch_id
            WHERE b.source = @source AND NOT EXISTS (
                SELECT FROM unnest(ARRAY[receipt.mention_id, receipt.holder_id, receipt.employer_id]) piece(id)
                WHERE NOT EXISTS (SELECT FROM ingestion.public_observation o
                                  WHERE o.id = piece.id AND o.batch_id = b.id OFFSET 0))
            """, new { source }))).AsList();
        if (proofs.Count == 0)
            return false;

        var participants = proofs.SelectMany(proof => new[] { proof.Holder, proof.Employer }).Distinct().ToArray();
        await db.ExecuteAsync(Command("""
            INSERT INTO read_model.projected_identity (
                entity_id, kind, display_name, normalized_name, observation_id, external_id, source_record_id,
                source, source_entity_id, revision, document_id, document_key)
            SELECT DISTINCT ON (e.entity_id) e.entity_id, party.kind, btrim(party.display_name), party.normalized_name,
                   o.id, o.external_id, o.source_record_id, b.source, party.source_entity_id, b.revision, d.id, d.external_id
            FROM unnest(@participants) selected(id)
            JOIN ingestion.observation o ON o.id = selected.id
            JOIN knowledge.identity_evidence e ON e.observation_id = o.id
            JOIN knowledge.identity_observation party ON party.observation_id = o.id
            JOIN ingestion.batch b ON b.id = o.batch_id
            JOIN ingestion.document d ON d.id = b.document_id
            ORDER BY e.entity_id, b.revision, o.id
            ON CONFLICT (entity_id) DO NOTHING
            """, new { participants }));

        var roles = proofs.Select(proof => proof.Position).ToArray();
        await db.ExecuteAsync(Command("""
            INSERT INTO read_model.projected_position (
                observation_id, person_id, organization_id, source, revision, document_id, document_key, external_id,
                source_record_id, employer_person_id, employer_position_observation_id)
            SELECT p.observation_id, p.person_id, p.organization_id, b.source, b.revision, d.id, d.external_id,
                   o.external_id, o.source_record_id, p.employer_person_id, p.employer_position_observation_id
            FROM unnest(@roles) selected(id)
            JOIN knowledge.position p ON p.observation_id = selected.id
            JOIN read_model.projected_identity holder ON holder.entity_id = p.person_id
            JOIN read_model.projected_identity employer ON employer.entity_id = p.organization_id
            JOIN ingestion.observation o ON o.id = p.observation_id
            JOIN ingestion.batch b ON b.id = o.batch_id
            JOIN ingestion.document d ON d.id = b.document_id
            ON CONFLICT (observation_id) DO NOTHING
            """, new { roles }));

        await db.ExecuteAsync(Command("""
            SELECT read_model.refresh_scoped_graph_edges(@source, affected.revision, affected.revision)
            FROM (
                SELECT DISTINCT p.revision FROM read_model.projected_position p
                WHERE p.observation_id = ANY(@roles) AND NOT EXISTS (
                    SELECT FROM read_model.graph_edge e WHERE e.observation_id = p.observation_id AND e.fact_kind = 'position')
            ) affected ORDER BY affected.revision
            """, new { roles, source }));
        return true;
    }
}
