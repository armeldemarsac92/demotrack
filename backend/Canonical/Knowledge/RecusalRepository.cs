using System.Text.Json;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

internal sealed class RecusalRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private CommandDefinition Command(string sql, object? args = null) =>
        new(sql, args, tx, cancellationToken: token);

    internal static async Task<RecusalActReference[]> ReferencesAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var records = await connection.QueryAsync<RecusalActReference>(new CommandDefinition("""
            SELECT detail.observation_id AS ProofId, detail.act_number AS ActNumber, detail.signed_on AS SignedOn,
                   detail.reference_key AS ReferenceKey, detail.reference_url AS ReferenceUrl,
                   detail.text_id AS TextId, detail.nor AS Nor, detail.article_id AS ArticleId, observed.external_id AS ExternalId
            FROM (
                SELECT decision.representative, decision.disputed, count(*) OVER (PARTITION BY act.act_number) AS alternatives
                FROM read_model.resolved_recusal decision
                JOIN ingestion.recusal_observation act ON act.observation_id = decision.representative
            ) d
            JOIN ingestion.recusal_observation detail ON detail.observation_id = d.representative
            JOIN ingestion.observation observed ON observed.id = detail.observation_id
            WHERE d.alternatives = 1 AND NOT d.disputed
            """, cancellationToken: token));
        return records.ToArray();
    }

    internal Task<bool> HasActsAsync(string source) => db.ExecuteScalarAsync<bool>(Command("""
        SELECT EXISTS (
            SELECT FROM ingestion.recusal_edition_member member
            JOIN ingestion.batch batch ON batch.id = member.batch_id WHERE batch.source = @source
        )
        """, new { source }));

    internal async Task<RecusalWitness[]> ReadAsync()
    {
        await db.ExecuteAsync(Command("SELECT pg_advisory_xact_lock(hashtextextended('knowledge.recusal_resolution', 0))"));
        var rows = await db.QueryAsync<Member>(Command("""
            WITH latest AS (
                SELECT DISTINCT ON (batch.source, member.act_number) member.*
                FROM ingestion.recusal_edition_member member
                JOIN knowledge.snapshot_publication published ON published.batch_id = member.batch_id
                JOIN ingestion.batch batch ON batch.id = published.batch_id
                JOIN knowledge.source_projection current ON current.source = batch.source AND current.revision >= batch.revision
                ORDER BY batch.source, member.act_number, batch.revision DESC
            ), allowed AS MATERIALIZED (
                SELECT id, external_id FROM read_model.prevention_proof WHERE kind = 'recusal'
            )
            SELECT m.batch_id AS "BatchId", coalesce(p.id, 0) AS "Id", m.act_number AS "Number", m.signed_on AS "SignedOn",
                   m.reference_key AS "Reference", coalesce(detail.reference_url, '') AS "Url", m.text_id AS "TextId",
                   m.nor, m.article_id AS "ArticleId", p.external_id AS "ExternalId", detail.scope IS NOT NULL AS "HasScope",
                   detail.effective_on IS NOT NULL AS "HasDate", detail.transfer_to IS NOT NULL AS "HasTransfer"
            FROM latest m
            LEFT JOIN ingestion.recusal_observation detail ON (detail.batch_id, detail.act_number) = (m.batch_id, m.act_number)
            LEFT JOIN allowed p ON p.id = detail.observation_id
            WHERE m.signed_on IS NOT NULL AND m.reference_key IS NOT NULL
              AND (detail.observation_id IS NULL OR p.id IS NOT NULL)
            """));
        return rows.Select(row => new RecusalWitness(row.BatchId,
            new(row.Id, row.Number, row.SignedOn, row.Reference, row.Url, row.TextId, row.Nor, row.ArticleId, row.ExternalId),
            row.HasScope, row.HasDate, row.HasTransfer)).ToArray();
    }

    private const string Aliases = """
        jsonb_to_recordset(@aliases::jsonb) AS a(measure_id text, observation_id bigint, witness_batch_id uuid,
            act_number text, scope text, external_id text)
        """;

    internal async Task<HashSet<long>> HonorWithdrawalsAsync(RecusalResolution[] decisions)
    {
        var affected = await db.QueryAsync<long>(Command($"""
            INSERT INTO knowledge.recusal_alias_evidence
                (observation_id, witness_batch_id, act_number, scope, external_id)
            SELECT a.observation_id, a.witness_batch_id, a.act_number, a.scope, a.external_id
            FROM {Aliases}
            JOIN ingestion.observation observation ON observation.id = a.observation_id
            JOIN ingestion.batch batch ON batch.id = observation.batch_id
            JOIN ingestion.withdrawal w ON (w.source, w.scope, w.external_id) = (batch.source, a.scope, a.external_id)
            ON CONFLICT DO NOTHING
            RETURNING observation_id
            """, new { aliases = JsonSerializer.Serialize(decisions.SelectMany(d => d.Aliases()), Wire) }));
        return affected.ToHashSet();
    }

    internal Task SaveAsync(RecusalResolution[] decisions)
    {
        var rows = decisions.Select(d => new
        {
            MeasureId = d.Id,
            Representative = d.Primary.Act.ProofId,
            OfficeProof = d.Office.Act.ProofId,
            ProofIds = d.Proofs.Select(item => item.Act.ProofId).Order(),
            d.Disputed
        });
        return db.ExecuteAsync(Command($"""
            UPDATE knowledge.recusal_resolution current SET retired_at = clock_timestamp()
            WHERE retired_at IS NULL AND NOT EXISTS (
                SELECT FROM jsonb_to_recordset(@decisions::jsonb)
                    AS next(measure_id text, representative bigint, office_proof bigint, proof_ids bigint[], disputed boolean)
                WHERE (next.measure_id, next.representative, next.office_proof, next.proof_ids, next.disputed) =
                      (current.measure_id, current.representative, current.office_proof, current.proof_ids, current.disputed)
            );

            INSERT INTO knowledge.recusal_resolution(measure_id, representative, office_proof, proof_ids, disputed)
            SELECT * FROM jsonb_to_recordset(@decisions::jsonb)
                AS next(measure_id text, representative bigint, office_proof bigint, proof_ids bigint[], disputed boolean)
            ON CONFLICT (measure_id) WHERE retired_at IS NULL DO NOTHING;

            INSERT INTO knowledge.recusal_alias_evidence
                (resolution_id, observation_id, witness_batch_id, act_number, scope, external_id)
            SELECT d.id, a.observation_id, a.witness_batch_id, a.act_number, a.scope, a.external_id
            FROM {Aliases}
            JOIN knowledge.recusal_resolution d ON d.measure_id = a.measure_id AND d.retired_at IS NULL
            ON CONFLICT DO NOTHING
            """, new
        {
            decisions = JsonSerializer.Serialize(rows, Wire),
            aliases = JsonSerializer.Serialize(decisions.SelectMany(d => d.Aliases()), Wire)
        }));
    }

    private sealed record Member(Guid BatchId, long Id, string Number, DateOnly SignedOn, string Reference, string Url,
        string? TextId, string? Nor, string? ArticleId, string? ExternalId, bool HasScope, bool HasDate, bool HasTransfer);
}
