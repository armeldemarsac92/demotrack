using System.Globalization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalDirectoryReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/api/canonical/directory", async (string? kind, string? view, string? after, string? limit,
            CanonicalDirectoryReads reads, CancellationToken token) =>
        {
            var scope = (kind, view) switch
            {
                ("organization", null or "roots") => "roots",
                ("organization", "all") => "all",
                ("person", null) => "person",
                _ => null
            };
            if (scope is null || !TryReadCursor(after, scope, out var cursor))
                return Results.BadRequest();

            var size = 24;
            if (limit is not null && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out size) ||
                size is < 1 or > 100))
                return Results.BadRequest();

            var rows = await reads.ReadAsync(scope, cursor, size + 1, token);
            return Results.Ok(new
            {
                items = rows.Take(size).Select(row => new { row.Id, row.Kind, row.Name, row.Subtitle }),
                next = rows.Count > size ? $"{scope}/{rows[size - 1].Id:D}/{rows[size - 1].SortName}" : null
            });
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

    private async Task<List<DirectoryRow>> ReadAsync(string scope, DirectoryCursor? cursor, int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return (await connection.QueryAsync<DirectoryRow>(new CommandDefinition(
            scope == "person" ? People : Organizations,
            new { roots = scope == "roots", afterName = cursor?.Name, afterId = cursor?.Id, limit },
            commandTimeout: 2, cancellationToken: token))).AsList();
    }

    // Keep publication checks correlated so the ordered directory indexes can stop at the page boundary.
    private const string Organizations = """
        WITH page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id
            FROM read_model.projected_identity AS entry
            WHERE entry.kind = 'organization' AND entry.source = 'dila'
              AND entry.revision = (
                  SELECT active.revision FROM ingestion.source AS active
                  JOIN knowledge.source_projection AS published
                    ON (published.source, published.revision) = (active.key, active.revision)
                  WHERE active.key = 'dila'
              )
              AND (@afterName::text IS NULL OR (entry.normalized_name COLLATE "C", entry.entity_id) > (@afterName, @afterId))
              AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = entry.observation_id OFFSET 0)
              AND (NOT @roots OR NOT EXISTS (
                  SELECT FROM read_model.graph_edge AS hierarchy
                  JOIN read_model.projected_identity AS parent ON parent.entity_id = hierarchy.to_id
                    AND (parent.source, parent.revision, parent.document_id) = (entry.source, entry.revision, entry.document_id)
                  WHERE hierarchy.from_id = entry.entity_id AND hierarchy.to_id <> entry.entity_id
                    AND (hierarchy.source, hierarchy.revision, hierarchy.document_id) = (entry.source, entry.revision, entry.document_id)
                    AND hierarchy.relationship_type IN ('PART_OF', 'DIRECTORY_GROUPING')
                    AND hierarchy.fact_kind = 'relationship' AND parent.kind = 'organization'
                    AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = hierarchy.observation_id OFFSET 0)
                    AND EXISTS (SELECT FROM ingestion.public_observation WHERE id = parent.observation_id OFFSET 0)
                  OFFSET 0
              ))
            ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
            LIMIT @limit
        )
        SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name,
               CASE WHEN organization.organization_kind = 'directory_group' THEN 'Rubrique de l’annuaire'
                    ELSE organization.original_type END AS Subtitle, entry.normalized_name AS SortName
        FROM page AS entry
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = entry.observation_id
        ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
        """;

    private const string People = """
        WITH page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name
            FROM read_model.projected_identity AS entry
            WHERE entry.kind = 'person'
              AND EXISTS (
                  SELECT FROM read_model.resolve_graph_node(entry.entity_id) AS resolved
                  WHERE resolved.entity_id = entry.entity_id OFFSET 0
              )
              AND read_model.search_identity_is_current(entry.entity_id)
              AND (@afterName::text IS NULL OR (entry.normalized_name COLLATE "C", entry.entity_id) > (@afterName, @afterId))
            ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
            LIMIT @limit
        )
        SELECT page.entity_id AS Id, page.kind, page.display_name AS Name,
               coalesce(role.title, decision.title) AS Subtitle, page.normalized_name AS SortName
        FROM page
        LEFT JOIN LATERAL (
            SELECT detail.title
            FROM read_model.projected_position AS position
            JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
            JOIN ingestion.observation AS observation ON observation.id = position.observation_id
            WHERE position.person_id = page.entity_id
              AND read_model.career_position_is_public(position.observation_id)
            ORDER BY detail.effective_from DESC NULLS LAST, observation.observed_on DESC NULLS LAST, position.observation_id DESC
            LIMIT 1
        ) AS role ON true
        LEFT JOIN LATERAL (
            SELECT decision.title
            FROM read_model.nominal_decision AS decision
            WHERE decision.subject_id = page.entity_id AND role.title IS NULL
            ORDER BY decision.published_on DESC NULLS LAST, decision.observation_id DESC
            LIMIT 1
        ) AS decision ON true
        ORDER BY page.normalized_name COLLATE "C", page.entity_id
        """;

    private sealed record DirectoryCursor(string Name, Guid Id);
    private sealed record DirectoryRow(Guid Id, string Kind, string Name, string? Subtitle, string SortName);
}
