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

    private const string NoticeFields = """
        SELECT mandate.position_observation_id AS PositionEvidenceId, mandate.position_key AS PositionKey,
               mandate.position_locator AS PositionLocator, mandate.declaration_observation_id AS DeclarationEvidenceId,
               mandate.declaration_locator AS DeclarationLocator, mandate.person_id AS PersonId,
               mandate.organization_id AS OrganizationId, mandate.siren, mandate.revision,
               mandate.collected_at AS CollectedAt, document.version AS EvidenceId, document.id AS DocumentId,
               document.external_id AS DocumentKey, document.url AS DocumentUrl, document.sha256 AS DocumentSha256,
               document.producer, document.title AS Document, document.license, document.published_on AS PublishedOn,
               document.collected_at AS DocumentCollectedAt, proof.record_url AS RecordUrl, proof.locator, proof.nature
        FROM matches AS mandate
        JOIN ingestion.bodacc_mandate_notice AS proof ON proof.batch_id = mandate.batch_id
        JOIN ingestion.document AS document ON document.id = proof.document_id
        ORDER BY mandate.position_observation_id, proof.ordinal
        """;

    private const string ForPerson = """
        WITH person_scope AS (
            SELECT coalesce(anchor.canonical_id, entry.entity_id) AS canonical_id
            FROM read_model.identity AS entry
            LEFT JOIN LATERAL (
                SELECT canonical_id FROM read_model.identity_link WHERE alias_id = entry.entity_id LIMIT 1
            ) AS anchor ON true
            WHERE entry.entity_id = @id AND entry.kind = 'person'
        ), person_members AS (
            SELECT canonical_id AS person_id FROM person_scope
            UNION
            SELECT link.alias_id FROM person_scope JOIN read_model.identity_link AS link USING (canonical_id)
        ), matches AS MATERIALIZED (
            SELECT mandate.*
            FROM read_model.bodacc_mandate AS mandate JOIN person_members AS member USING (person_id)
            WHERE mandate.position_observation_id > @after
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
