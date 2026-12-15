using System.Globalization;
using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalDirectoryReads
{
    public static async Task<IResult> ReadAsync(NpgsqlDataSource dataSource, string? kind, string? view,
        string? source, string? after, string? limit, string? page, CancellationToken token)
    {
        if (kind is not ("person" or "organization") || source is not (null or "dila" or "hatvp") ||
            (kind == "person" ? view is not null || source is not null : view is not (null or "roots" or "all")))
            return Results.BadRequest();

        source ??= "dila";
        var directoryView = kind == "person" ? "person" : view ?? (source == "dila" ? "roots" : "all");
        var scope = kind == "person" || source == "dila" ? directoryView : $"{directoryView}-{source}";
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

        if (directoryView == "roots" && source != "dila")
            return Results.Ok(new { items = Array.Empty<DirectoryRow>(), next = (string?)null });

        var skip = (pageNumber - 1) * size;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction, cancellationToken: token));
        if (directoryView == "person" && skip > 0)
        {
            // Old numbered links must cross proof-checked aliases. Walk the index in bounded
            // moves without evaluating a subtitle or returning a row for each skipped person.
            const string previous = $$"""
                DECLARE previous NO SCROLL CURSOR FOR
                {{CurrentDirectoryRevisions}}
                SELECT entry.normalized_name AS Name, entry.entity_id AS Id
                {{VisiblePeople}}
                ORDER BY entry.normalized_name COLLATE "C", entry.entity_id LIMIT @skip
                """;
            await connection.ExecuteAsync(new CommandDefinition(previous, new { skip }, transaction,
                commandTimeout: 2, cancellationToken: token));
            for (var remaining = skip - 1; remaining > 0; remaining -= 2000)
            {
                var move = FormattableString.Invariant($"MOVE FORWARD {Math.Min(remaining, 2000)} FROM previous");
                await connection.ExecuteAsync(new CommandDefinition(move, transaction: transaction,
                    commandTimeout: 2, cancellationToken: token));
            }
            cursor = await connection.QuerySingleOrDefaultAsync<DirectoryCursor>(new CommandDefinition(
                "FETCH NEXT FROM previous", transaction: transaction, commandTimeout: 2, cancellationToken: token));
            if (cursor is null)
                return Results.Ok(new { items = Array.Empty<DirectoryRow>(), next = (string?)null });
            skip = 0;
        }

        var sql = directoryView switch
        {
            "person" => People(cursor is not null),
            "roots" => OrganizationRoots,
            _ => Organizations
        };
        var rows = (await connection.QueryAsync<DirectoryRow>(new CommandDefinition(sql,
            new { source, afterName = cursor?.Name, afterId = cursor?.Id, limit = size + 1, skip },
            transaction, commandTimeout: 2, cancellationToken: token))).AsList();
        await transaction.CommitAsync(token);
        return Results.Ok(new
        {
            items = rows.Take(size).Select(row => new { row.Id, row.Kind, row.Name, row.Subtitle }),
            next = rows.Count > size ? $"{scope}/{rows[size - 1].Id:D}/{rows[size - 1].SortName}" : null
        });
    }

    public static async Task<IResult> EntitiesAsync(NpgsqlDataSource dataSource, string? kind, string? name,
        Guid? after, int? limit, CancellationToken token)
    {
        if (kind is not (null or "person" or "organization") || name?.Length > 120 || limit is < 1 or > 100)
            return Results.BadRequest();

        var size = limit ?? 25;
        var prefix = name is null ? "" : ObservationNames.Normalize(name);
        var rows = await ReadRowsAsync<EntityRow>(dataSource,
            Entities(kind is not null, prefix.Length > 0, after is not null),
            new { kind, prefix, after, limit = size + 1 }, token);
        return Results.Ok(new { items = rows.Take(size), next = rows.Count > size ? rows[size - 1].Id : (Guid?)null });
    }

    internal static async Task<Guid[]> ReadOrganizationRootIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int skip, int limit, CancellationToken token)
    {
        var rows = await connection.QueryAsync<DirectoryRow>(new CommandDefinition(OrganizationRoots,
            new { source = "dila", afterName = (string?)null, afterId = (Guid?)null, limit, skip },
            transaction, commandTimeout: 2, cancellationToken: token));
        return rows.Select(row => row.Id).ToArray();
    }

    internal static async Task<List<T>> ReadRowsAsync<T>(NpgsqlDataSource dataSource, string sql, object parameters,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition("SET LOCAL jit = off", transaction: transaction,
            cancellationToken: token));
        var rows = (await connection.QueryAsync<T>(new CommandDefinition(sql, parameters, transaction,
            commandTimeout: 2, cancellationToken: token))).AsList();
        await transaction.CommitAsync(token);
        return rows;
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

    internal const string OrganizationSubtitle = """
        CASE organization.organization_kind
            WHEN 'directory_group' THEN 'Rubrique de l’annuaire'
            WHEN 'declared_municipality' THEN 'Commune déclarée'
            WHEN 'declared_organization' THEN 'Organisme déclaré'
            ELSE organization.original_type END
        """;

    private const string OrganizationRows = $$"""
        SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name,
               {{OrganizationSubtitle}} AS Subtitle, entry.normalized_name AS SortName
        FROM page AS entry
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = entry.observation_id
        ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
        """;

    private const string CurrentDirectoryRevisions = """
        WITH current_revision AS MATERIALIZED (
            SELECT source, revision FROM read_model.directory_current_revision
        )
        """;

    private const string PublicDirectoryEntry = $$"""
        CASE WHEN (entry.source, entry.revision) IN (SELECT source, revision FROM current_revision) THEN
            EXISTS (
                SELECT FROM ingestion.public_observation AS proof
                WHERE proof.id = entry.observation_id AND {{LinkedDocumentIsPublic}}
                OFFSET 0
            ) AND read_model.directory_source_proof_is_public(entry)
        ELSE false END
        """;

    private const string CanonicalDirectoryEntry = """
        NOT EXISTS (
            SELECT FROM read_model.directory_alias_candidate AS alias
            WHERE alias.alias_id = entry.entity_id AND read_model.directory_visible_anchor(alias.alias_id) <> alias.alias_id
            OFFSET 0
        )
        """;

    private const string VisiblePeople = $$"""
        FROM read_model.projected_identity AS entry
        WHERE entry.kind = 'person' AND {{PublicDirectoryEntry}} AND {{CanonicalDirectoryEntry}}
        """;

    private static string People(bool hasCursor) => $$"""
        {{CurrentDirectoryRevisions}}, page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name
            {{VisiblePeople}}
              {{(hasCursor ? "AND (entry.normalized_name COLLATE \"C\", entry.entity_id) > (@afterName, @afterId)" : "")}}
            {{PageOrder}}
        )
        SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name,
               coalesce(role.title, read_model.directory_decision_subtitle(entry.entity_id)) AS Subtitle,
               entry.normalized_name AS SortName
        FROM page AS entry
        LEFT JOIN LATERAL (
            SELECT candidate.title
            FROM (
                SELECT detail.title, detail.effective_from, proof.observed_on, position.observation_id,
                       position.source, position.revision, position.person_id, position.organization_id
                FROM read_model.projected_position AS position
                JOIN ingestion.position_observation AS detail ON detail.observation_id = position.observation_id
                JOIN ingestion.observation AS proof ON proof.id = position.observation_id
                WHERE position.person_id = entry.entity_id
                ORDER BY detail.effective_from DESC NULLS LAST, proof.observed_on DESC NULLS LAST, position.observation_id DESC
                OFFSET 0
            ) AS candidate
            WHERE (candidate.source, candidate.revision) IN (SELECT source, revision FROM current_revision)
              AND EXISTS (
                  SELECT FROM read_model.position AS visible
                  WHERE (visible.observation_id, visible.person_id) = (candidate.observation_id, candidate.person_id)
                    AND visible.organization_id IS NOT DISTINCT FROM candidate.organization_id
                  OFFSET 0
              )
              AND NOT EXISTS (
                  SELECT FROM ingestion.observation_document AS linked
                  JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                  WHERE linked.observation_id = candidate.observation_id
              )
            ORDER BY candidate.effective_from DESC NULLS LAST, candidate.observed_on DESC NULLS LAST, candidate.observation_id DESC
            LIMIT 1
        ) AS role ON true
        ORDER BY entry.normalized_name COLLATE "C", entry.entity_id
        """;

    private static string Entities(bool filterKind, bool filterName, bool hasCursor)
    {
        var kind = filterKind ? "AND entry.kind = @kind" : "";
        var cursor = hasCursor ? "AND entry.entity_id > @after" : "";
        var matches = filterName ? $$"""
            , alias_matches AS MATERIALIZED (
                SELECT read_model.directory_visible_anchor(entry.entity_id) AS entity_id
                FROM read_model.directory_alias_candidate AS alias
                JOIN read_model.projected_identity AS entry ON entry.entity_id = alias.alias_id
                WHERE entry.normalized_name LIKE @prefix || '%' {{kind}} AND {{PublicDirectoryEntry}}
            ), matches AS (
                SELECT entry.entity_id FROM read_model.projected_identity AS entry
                WHERE entry.normalized_name LIKE @prefix || '%' {{kind}} {{cursor}}
                UNION
                SELECT entry.entity_id FROM alias_matches AS entry WHERE entry.entity_id IS NOT NULL {{cursor}}
            )
            """ : "";
        var candidates = filterName
            ? "FROM (SELECT entity_id FROM matches ORDER BY entity_id OFFSET 0) AS matched JOIN read_model.projected_identity AS entry USING (entity_id)"
            : "FROM read_model.projected_identity AS entry";
        return $$"""
            {{CurrentDirectoryRevisions}}{{matches}}, page AS MATERIALIZED (
                SELECT entry.entity_id, entry.kind, entry.display_name
                {{candidates}}
                WHERE {{PublicDirectoryEntry}} AND {{CanonicalDirectoryEntry}} {{kind}} {{cursor}}
                ORDER BY entry.entity_id LIMIT @limit
            )
            SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name,
                   read_model.directory_identity_state(entry.entity_id) AS IdentityState
            FROM page AS entry
            ORDER BY entry.entity_id
            """;
    }

    private sealed record DirectoryCursor(string Name, Guid Id);
    private sealed record DirectoryRow(Guid Id, string Kind, string Name, string? Subtitle, string SortName);
    private sealed record EntityRow(Guid Id, string Kind, string Name, string IdentityState);
}
