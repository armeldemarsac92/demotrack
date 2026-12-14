using System.Globalization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalDirectoryReads
{
    public static async Task<IResult> ReadAsync(NpgsqlDataSource dataSource, string? kind, string? view,
        string? source, string? after, string? limit, string? page, CancellationToken token)
    {
        if (kind != "organization" || view is not (null or "roots" or "all") || source is not (null or "dila" or "hatvp"))
            return Results.BadRequest();

        source ??= "dila";
        view ??= source == "dila" ? "roots" : "all";
        var scope = source == "dila" ? view : $"{view}-{source}";
        if ((after is not null && page is not null) || !TryReadCursor(after, scope, out var cursor))
            return Results.BadRequest();

        var size = 24;
        if (limit is not null && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out size) ||
            size is < 1 or > 100))
            return Results.BadRequest();

        var pageNumber = 1;
        if (page is not null && (!int.TryParse(page, NumberStyles.None, CultureInfo.InvariantCulture, out pageNumber) ||
            pageNumber is < 1 or > 2000))
            return Results.BadRequest();

        if (view == "roots" && source != "dila")
            return Results.Ok(new { items = Array.Empty<DirectoryRow>(), next = (string?)null });

        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = (await connection.QueryAsync<DirectoryRow>(new CommandDefinition(
            view == "roots" ? OrganizationRoots : Organizations,
            new { source, afterName = cursor?.Name, afterId = cursor?.Id, limit = size + 1, skip = (pageNumber - 1) * size },
            commandTimeout: 2, cancellationToken: token))).AsList();
        return Results.Ok(new
        {
            items = rows.Take(size).Select(row => new { row.Id, row.Kind, row.Name, row.Subtitle }),
            next = rows.Count > size ? $"{scope}/{rows[size - 1].Id:D}/{rows[size - 1].SortName}" : null
        });
    }

    private static bool TryReadCursor(string? value, string scope, out DirectoryCursor? cursor)
    {
        cursor = null;
        if (value is null)
            return true;

        if (value.Split('/') is not [var cursorScope, var id, var name] || cursorScope != scope ||
            id.Length != 36 || !Guid.TryParseExact(id, "D", out var parsedId) || name.Contains('\0'))
            return false;

        cursor = new(name, parsedId);
        return true;
    }

    private const string ActiveEdition = """
        WITH active AS MATERIALIZED (
            SELECT edition.id, edition.revision
            FROM (
                SELECT id, revision FROM ingestion.batch
                WHERE source = @source AND publication_scope = ''
                ORDER BY revision DESC LIMIT 1
            ) AS edition
            JOIN knowledge.source_projection AS published
              ON (published.source, published.revision) = (@source, edition.revision)
        )
        """;

    private const string PageOrder = """
        ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
        LIMIT @limit OFFSET @skip
        """;

    private const string AfterCursor = """
        (@afterName::text IS NULL OR (entry.normalized_name COLLATE "C", entry.entity_id) > (@afterName, @afterId))
        """;

    private const string Organizations = $$"""
        {{ActiveEdition}}, page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id
            FROM read_model.projected_identity AS entry
            WHERE entry.kind = 'organization' AND entry.source = @source
              AND entry.revision = (SELECT revision FROM active)
              AND EXISTS (
                  SELECT FROM ingestion.public_observation AS proof
                  WHERE proof.id = entry.observation_id AND {{LinkedDocumentIsPublic}}
                  OFFSET 0
              )
              AND {{AfterCursor}}
            {{PageOrder}}
        )
        {{OrganizationRows}}
        """;

    // Roots can be sparse. Read proofs from the edition once and match both ends of each hierarchy edge.
    private const string OrganizationRoots = $$"""
        {{ActiveEdition}}, visible AS MATERIALIZED (
            SELECT proof.id FROM ingestion.public_directory_observation_ids((SELECT id FROM active)) AS proof
            WHERE {{LinkedDocumentIsPublic}}
        ), directory AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id, entry.document_id
            FROM read_model.projected_identity AS entry
            JOIN visible AS proof ON proof.id = entry.observation_id
            WHERE entry.kind = 'organization' AND entry.source = @source
              AND entry.revision = (SELECT revision FROM active)
        ), children AS MATERIALIZED (
            SELECT edge.subject_id, edge.document_id
            FROM read_model.projected_relationship AS edge
            JOIN visible AS proof ON proof.id = edge.observation_id
            JOIN ingestion.relationship_observation AS detail ON detail.observation_id = edge.observation_id
            JOIN directory AS parent ON (parent.entity_id, parent.document_id) = (edge.object_id, edge.document_id)
            WHERE edge.source = @source AND edge.revision = (SELECT revision FROM active)
              AND edge.subject_id <> edge.object_id AND detail.relationship_type IN ('PART_OF', 'DIRECTORY_GROUPING')
        ), page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id
            FROM directory AS entry
            WHERE {{AfterCursor}} AND (entry.entity_id, entry.document_id) NOT IN (
                SELECT subject_id, document_id FROM children
            )
            {{PageOrder}}
        )
        {{OrganizationRows}}
        """;

    private const string LinkedDocumentIsPublic = """
        NOT EXISTS (
            SELECT FROM ingestion.observation_document AS linked
            JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
            WHERE linked.observation_id = proof.id OFFSET 0
        )
        """;

    private const string OrganizationRows = """
        SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name,
               CASE WHEN organization.organization_kind = 'directory_group' THEN 'Rubrique de l’annuaire'
                    ELSE organization.original_type END AS Subtitle, entry.normalized_name AS SortName
        FROM page AS entry
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = entry.observation_id
        ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
        """;

    private sealed record DirectoryCursor(string Name, Guid Id);
    private sealed record DirectoryRow(Guid Id, string Kind, string Name, string? Subtitle, string SortName);
}
