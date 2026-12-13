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
        }).CacheOutput(CanonicalOutputCache.Policy);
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
        var sql = scope switch
        {
            "person" => People,
            "roots" => OrganizationRoots,
            _ => Organizations
        };
        return (await connection.QueryAsync<DirectoryRow>(new CommandDefinition(
            sql, new { afterName = cursor?.Name, afterId = cursor?.Id, limit },
            commandTimeout: 2, cancellationToken: token))).AsList();
    }

    // The full listing can stop at the page boundary using the directory index.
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
            ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
            LIMIT @limit
        )
        """ + "\n" + OrganizationRows;

    // Roots may occupy only a handful of places in an entire edition.
    private const string OrganizationRoots = """
        WITH active AS MATERIALIZED (
            SELECT batch.id, batch.revision
            FROM ingestion.source AS source
            JOIN knowledge.source_projection AS projection
              ON (projection.source, projection.revision) = (source.key, source.revision)
            JOIN ingestion.batch AS batch
              ON (batch.source, batch.revision) = (source.key, source.revision)
            WHERE source.key = 'dila'
        ), visible AS MATERIALIZED (
            SELECT proof.id FROM ingestion.public_directory_observation_ids((SELECT id FROM active)) AS proof
        ), directory AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id, entry.document_id
            FROM active
            JOIN read_model.projected_identity AS entry ON entry.source = 'dila' AND entry.revision = active.revision
            JOIN visible AS proof ON proof.id = entry.observation_id
            WHERE entry.kind = 'organization'
        ), children AS MATERIALIZED (
            SELECT hierarchy.from_id, hierarchy.document_id
            FROM active
            JOIN read_model.graph_edge AS hierarchy ON hierarchy.source = 'dila' AND hierarchy.revision = active.revision
            JOIN visible AS proof ON proof.id = hierarchy.observation_id
            JOIN directory AS parent ON (parent.entity_id, parent.document_id) = (hierarchy.to_id, hierarchy.document_id)
            WHERE hierarchy.from_id <> hierarchy.to_id AND hierarchy.fact_kind = 'relationship'
              AND hierarchy.relationship_type IN ('PART_OF', 'DIRECTORY_GROUPING')
        ), page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id
            FROM directory AS entry
            WHERE (@afterName::text IS NULL OR (entry.normalized_name COLLATE "C", entry.entity_id) > (@afterName, @afterId))
              AND NOT EXISTS (
                  SELECT FROM children WHERE (children.from_id, children.document_id) = (entry.entity_id, entry.document_id)
              )
            ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
            LIMIT @limit
        )
        """ + "\n" + OrganizationRows;

    private const string OrganizationRows = """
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
            SELECT candidate.title
            FROM (
                SELECT detail.title, detail.effective_from, observation.observed_on, position.observation_id
                FROM read_model.projected_position AS position
                JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
                JOIN ingestion.observation AS observation ON observation.id = position.observation_id
                WHERE position.person_id = page.entity_id
                ORDER BY detail.effective_from DESC NULLS LAST, observation.observed_on DESC NULLS LAST, position.observation_id DESC
                -- Keep the proof check after the sort so it can stop at the first public role.
                OFFSET 0
            ) AS candidate
            WHERE read_model.career_position_is_public(candidate.observation_id)
            ORDER BY candidate.effective_from DESC NULLS LAST, candidate.observed_on DESC NULLS LAST, candidate.observation_id DESC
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
