using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalBodaccReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/entities/{id:guid}/bodacc-mandates", async (Guid id, long? after, int? limit,
            CanonicalBodaccReads reads, CancellationToken token) =>
        {
            if (after is < 0 || limit is < 1 or > 100)
            {
                return Results.BadRequest();
            }

            var size = limit ?? 25;
            var items = await reads.ReadAsync(ForPerson, new { id, after = after ?? 0, limit = size + 1 }, token);
            return Results.Ok(new { items = items.Take(size), next = items.Count > size ? items[size - 1].PositionEvidenceId : (long?)null });
        });
        routes.MapGet("/positions/{evidenceId:long}/bodacc-mandate", async (long evidenceId,
            CanonicalBodaccReads reads, CancellationToken token) =>
        {
            if (evidenceId < 1)
            {
                return Results.BadRequest();
            }

            var items = await reads.ReadAsync(ForPosition, new { evidenceId }, token);
            return items.SingleOrDefault() is { } item ? Results.Ok(item) : Results.NotFound();
        });
    }

    private async Task<List<MandateProof>> ReadAsync(string sql, object parameters, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await ReadAsync(connection, sql, parameters, null, token);
    }

    internal static async Task<List<MandateProof>> ReadAsync(NpgsqlConnection connection, string sql, object parameters,
        NpgsqlTransaction? transaction, CancellationToken token)
    {
        var rows = await connection.QueryAsync<NoticeRow>(new CommandDefinition(sql, parameters, transaction,
            commandTimeout: transaction is null ? 2 : 15, cancellationToken: token));
        return rows.GroupBy(row => row.PositionEvidenceId).Select(group =>
        {
            var first = group.First();
            return new MandateProof(first.PositionEvidenceId, first.PositionKey, first.PositionLocator,
                first.DeclarationEvidenceId, first.DeclarationLocator, first.PersonId, first.OrganizationId, first.Siren,
                CanonicalBodaccMandates.Source, first.Revision, first.CollectedAt,
                group.Select(row => new NoticeProof(row.EvidenceId, row.DocumentId, row.DocumentKey, row.DocumentUrl,
                    row.DocumentSha256, row.Producer, row.Document, row.License, row.PublishedOn, row.DocumentCollectedAt,
                    row.RecordUrl, row.Locator, row.Nature)).ToArray());
        }).ToList();
    }

    private const string NoticeColumns = """
        SELECT mandate.position_observation_id AS PositionEvidenceId, mandate.position_key AS PositionKey,
               mandate.position_locator AS PositionLocator, mandate.declaration_observation_id AS DeclarationEvidenceId,
               mandate.declaration_locator AS DeclarationLocator, mandate.person_id AS PersonId,
               mandate.organization_id AS OrganizationId, mandate.siren, mandate.revision,
               mandate.collected_at AS CollectedAt, document.version AS EvidenceId, document.id AS DocumentId,
               document.external_id AS DocumentKey, document.url AS DocumentUrl, document.sha256 AS DocumentSha256,
               document.producer, document.title AS Document, document.license, document.published_on AS PublishedOn,
               document.collected_at AS DocumentCollectedAt, proof.record_url AS RecordUrl, proof.locator, proof.nature
        """;

    private const string NoticeFields = NoticeColumns + "\n" + """
        FROM matches AS mandate
        JOIN ingestion.bodacc_mandate_notice AS proof ON proof.batch_id = mandate.batch_id
        JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY mandate.position_observation_id, proof.ordinal
        """;

    // Locate candidate mandates before checking which identity links and mandate proofs are still public.
    private const string ForPerson = """
        WITH requested_person AS (
            SELECT entry.entity_id
            FROM read_model.identity AS entry
            WHERE entry.entity_id = @id AND entry.kind = 'person'
        ), candidate_anchors AS (
            SELECT entity_id AS canonical_id FROM requested_person
            UNION
            SELECT link.canonical_id FROM requested_person AS requested
            JOIN knowledge.identity_link_candidate_endpoints AS link ON link.alias_id = requested.entity_id
        ), candidate_members AS (
            SELECT canonical_id, canonical_id AS person_id FROM candidate_anchors
            UNION
            SELECT anchor.canonical_id, link.alias_id FROM candidate_anchors AS anchor
            JOIN knowledge.identity_link_candidate_endpoints AS link USING (canonical_id)
        ), candidate_mandates AS MATERIALIZED (
            SELECT member.canonical_id, member.person_id, role.observation_id, batch.id AS batch_id
            FROM candidate_members AS member
            JOIN read_model.projected_position AS role ON role.person_id = member.person_id
            JOIN ingestion.source_scope AS scope ON scope.source = 'bodacc' AND scope.scope = role.external_id
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                (scope.source, scope.scope, scope.revision)
            WHERE role.source = 'hatvp' AND role.observation_id > @after
        ), matches AS MATERIALIZED (
            SELECT mandate.*
            FROM candidate_mandates AS candidate
            CROSS JOIN LATERAL (
                SELECT mandate.* FROM read_model.bodacc_mandate AS mandate
                WHERE mandate.batch_id = candidate.batch_id AND mandate.position_observation_id = candidate.observation_id
                  AND mandate.person_id = candidate.person_id
                LIMIT 1
            ) AS mandate
            WHERE candidate.canonical_id = (SELECT read_model.identity_anchor(entity_id) FROM requested_person)
              AND (candidate.person_id IN (@id, candidate.canonical_id)
                OR read_model.identity_anchor(candidate.person_id) = candidate.canonical_id)
            ORDER BY mandate.position_observation_id LIMIT @limit
        )

        """ + NoticeFields;

    private const string ForPosition = """
        WITH matches AS MATERIALIZED (
            SELECT * FROM read_model.bodacc_mandate WHERE position_observation_id = @evidenceId
        )

        """ + NoticeFields;

    internal const string ForPositionBatches = """
        WITH matches AS MATERIALIZED (
            SELECT * FROM read_model.bodacc_mandate WHERE batch_id = ANY(@batchIds) AND position_observation_id = ANY(@ids)
        )

        """ + NoticeFields;

    internal const string ForPositionBatchNoticePage = """
        WITH matches AS MATERIALIZED (
            SELECT * FROM read_model.bodacc_mandate WHERE batch_id = @batch AND position_observation_id = @id
        ), page AS MATERIALIZED (
            SELECT DISTINCT ON (proof.document_id) proof.*
            FROM matches AS mandate
            JOIN ingestion.bodacc_mandate_notice AS proof ON proof.batch_id = mandate.batch_id
            WHERE proof.document_id > @afterNotice
              AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document AS withdrawn WHERE withdrawn.id = proof.document_id)
            ORDER BY proof.document_id, proof.ordinal
            LIMIT @limit
        )
        """ + "\n" + NoticeColumns + "\n" + """
        FROM matches AS mandate
        JOIN page AS proof ON proof.batch_id = mandate.batch_id
        JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY proof.document_id
        """;

    internal sealed record MandateProof(long PositionEvidenceId, string PositionKey, string PositionLocator,
        long DeclarationEvidenceId, string DeclarationLocator, Guid PersonId, Guid OrganizationId, string Siren,
        string Source, long Revision, DateTime CollectedAt, NoticeProof[] Notices);

    internal sealed record NoticeProof(string EvidenceId, long DocumentId, string DocumentKey, string DocumentUrl,
        string DocumentSha256, string Producer, string Document, string License, DateOnly? PublishedOn,
        DateTime CollectedAt, string RecordUrl, string Locator, string Nature);

    private sealed record NoticeRow(long PositionEvidenceId, string PositionKey, string PositionLocator,
        long DeclarationEvidenceId, string DeclarationLocator, Guid PersonId, Guid OrganizationId, string Siren,
        long Revision, DateTime CollectedAt, string EvidenceId, long DocumentId, string DocumentKey, string DocumentUrl,
        string DocumentSha256, string Producer, string Document, string License, DateOnly? PublishedOn,
        DateTime DocumentCollectedAt, string RecordUrl, string Locator, string Nature);
}
