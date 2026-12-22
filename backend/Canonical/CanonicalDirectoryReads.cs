using System.Globalization;
using Dapper;
using Npgsql;
using static Demotrack.Canonical.Knowledge.DirectoryVisibility;

namespace Demotrack.Canonical;

internal static partial class CanonicalDirectoryReads
{
    public static async Task<IResult> ReadAsync(NpgsqlDataSource dataSource, string? kind, string? view,
        string? source, string? after, string? limit, string? page, CancellationToken token)
    {
        if (kind is not ("person" or "organization") || source is not (null or "dila" or "hatvp") ||
            (kind == "person" ? view is not null || source is not null : view is not (null or "roots" or "all" or "canonical")))
            return Results.BadRequest();

        if (view == "canonical" && source is not null)
            return Results.BadRequest();

        if (view != "canonical")
            source ??= "dila";
        var directoryView = kind == "person" ? "person" : view ?? (source == "dila" ? "roots" : "all");
        var scope = source == "hatvp" ? $"{directoryView}-{source}" : directoryView;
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
            "canonical" => CanonicalOrganizations,
            _ => Organizations
        };
        var rows = (await connection.QueryAsync<DirectoryRow>(new CommandDefinition(sql,
            new { source, afterName = cursor?.Name, afterId = cursor?.Id, limit = size + 1, skip },
            transaction, commandTimeout: 2, cancellationToken: token))).AsList();
        var pageRows = rows.Take(size).ToArray();
        var names = directoryView == "person"
            ? await ReadNameMatchesAsync(connection, transaction, pageRows.Select(row => row.Id).ToArray(), token)
            : null;
        await transaction.CommitAsync(token);
        return Results.Ok(new
        {
            items = pageRows.Select(row => names is not null && names.TryGetValue(row.Id, out var name)
                ? (object)new { row.Id, row.Kind, row.Name, row.Subtitle, name.Source, nameKey = row.SortName, name.NameMatches }
                : new { row.Id, row.Kind, row.Name, row.Subtitle }),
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
        var query = Entities(kind is not null, prefix.Length > 0, after is not null);
        if (kind == "organization" && prefix.Length > 0)
            query = OrganizationProofPlan + query;
        var rows = kind == "person"
            ? await ReadPersonEntitiesAsync(dataSource, query, prefix, after, size + 1, token)
            : await ReadRowsAsync<EntityRow>(dataSource, query, new { kind, prefix, after, limit = size + 1 }, token);
        return Results.Ok(new { items = rows.Take(size), next = rows.Count > size ? rows[size - 1].Id : (Guid?)null });
    }

    private static async Task<List<EntityRow>> ReadPersonEntitiesAsync(NpgsqlDataSource dataSource, string query,
        string prefix, Guid? after, int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        CommandDefinition Command(string sql, object? values = null) =>
            new(sql, values, transaction, commandTimeout: 2, cancellationToken: token);

        await connection.ExecuteAsync(Command("SET LOCAL jit = off"));
        const string kind = "person";
        // The restored schema resolves identity through its registered proof readers.
        // The clean schema exposes the links and provisional mentions directly.
        if (await connection.ExecuteScalarAsync<bool>(Command(
            "SELECT to_regclass('knowledge.identity_publication_link') IS NOT NULL")))
        {
            var restored = (await connection.QueryAsync<EntityRow>(Command(query, new { kind, prefix, after, limit }))).AsList();
            await transaction.CommitAsync(token);
            return restored;
        }

        await connection.ExecuteAsync(Command(OrganizationProofPlan));
        var page = new List<EntityCandidate>();
        while (page.Count < limit)
        {
            // Read enough candidates to account for redirected identities, while
            // keeping the proof reads bounded even for the largest requested page.
            var batchSize = Math.Min(101, (limit - page.Count) * 2);
            var candidates = (await connection.QueryAsync<EntityCandidate>(Command(
                Entities(true, prefix.Length > 0, after is not null, readPersonCandidates: true),
                new { kind, prefix, after, limit = batchSize }))).AsList();
            if (candidates.Count == 0)
                break;

            var ids = candidates.Select(row => row.Id).ToArray();
            var aliases = (await connection.QueryAsync<Guid>(Command("""
                SELECT DISTINCT alias_id FROM read_model.directory_alias_candidate
                WHERE alias_id = ANY(@ids)
                """, new { ids }))).ToArray();
            var hidden = new HashSet<Guid>();
            if (aliases.Length > 0)
            {
                var links = await connection.QueryAsync<(Guid Alias, Guid Canonical)>(Command("""
                    SELECT alias_id, canonical_id FROM read_model.current_person_link
                    WHERE alias_id = ANY(@aliases)
                    """, new { aliases }));
                foreach (var group in links.GroupBy(link => link.Alias))
                {
                    var anchors = group.Select(link => link.Canonical).Distinct().ToArray();
                    if (anchors.Length == 1 && anchors[0] != group.Key)
                        hidden.Add(group.Key);
                }
            }
            page.AddRange(candidates.Where(row => !hidden.Contains(row.Id)).Take(limit - page.Count));
            if (candidates.Count < batchSize)
                break;
            after = candidates[^1].Id;
        }

        if (page.Count == 0)
        {
            await transaction.CommitAsync(token);
            return [];
        }
        var pageIds = page.Select(row => row.Id).ToArray();
        var provisional = (await connection.QueryAsync<Guid>(Command("""
            SELECT entry.entity_id FROM read_model.projected_identity entry
            JOIN ingestion.person_mention mention USING (observation_id)
            WHERE entry.entity_id = ANY(@pageIds)
            """, new { pageIds }))).ToHashSet();
        var corroborated = (await connection.QueryAsync<Guid>(Command("""
            SELECT DISTINCT canonical_id FROM read_model.current_person_link
            WHERE canonical_id = ANY(@pageIds)
            """, new { pageIds }))).ToHashSet();
        var rows = page.Select(row => new EntityRow(row.Id, row.Kind, row.Name,
            provisional.Contains(row.Id) ? "provisional" :
            corroborated.Contains(row.Id) ? "corroborated" : "source_identity")).ToList();
        await transaction.CommitAsync(token);
        return rows;
    }

    internal static async Task<Guid[]> ReadOrganizationRootIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int skip, int limit, CancellationToken token)
    {
        var rows = await connection.QueryAsync<DirectoryRow>(new CommandDefinition(OrganizationRoots,
            new { source = "dila", afterName = (string?)null, afterId = (Guid?)null, limit, skip },
            transaction, commandTimeout: 2, cancellationToken: token));
        return rows.Select(row => row.Id).ToArray();
    }

    // The nested proof views have many possible join orders. Limit planning to
    // small groups on targeted directory reads, inside the read transaction.
    internal const string OrganizationProofPlan = "SET LOCAL join_collapse_limit = 4; SET LOCAL from_collapse_limit = 4;\n";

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

    private const string CanonicalOrganizations = $$"""
        {{CurrentDirectoryRevisions}}, page AS MATERIALIZED (
            SELECT entry.entity_id, entry.kind, entry.display_name, entry.normalized_name, entry.observation_id
            FROM read_model.projected_identity AS entry
            WHERE entry.kind = 'organization' AND {{AfterCursor}}
              AND {{PublicDirectoryEntry}} AND {{CanonicalOrganizationEntry}}
            {{PageOrder}}
        )
        {{OrganizationRows}}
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

    private static string Entities(bool filterKind, bool filterName, bool hasCursor, bool readPersonCandidates = false)
    {
        var kind = filterKind ? "AND entry.kind = @kind" : "";
        var cursor = hasCursor ? "AND entry.entity_id > @after" : "";
        var matches = filterName ? $$"""
            , alias_matches AS MATERIALIZED (
                SELECT CASE WHEN entry.kind = 'organization' THEN ({{PublicOrganizationAnchor}})
                            ELSE read_model.directory_visible_anchor(entry.entity_id) END AS entity_id
                FROM read_model.search_alias AS alias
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
        var canonical = readPersonCandidates ? "" : $$"""
            AND CASE WHEN entry.kind = 'organization' THEN {{CanonicalOrganizationEntry}}
                     ELSE {{CanonicalPersonEntry}} END
            """;
        var state = readPersonCandidates ? "" : ", read_model.directory_identity_state(entry.entity_id) AS IdentityState";
        return $$"""
            {{CurrentDirectoryRevisions}}{{matches}}, page AS MATERIALIZED (
                SELECT entry.entity_id, entry.kind, entry.display_name
                {{candidates}}
                WHERE {{PublicDirectoryEntry}} {{kind}} {{cursor}}
                  {{canonical}}
                ORDER BY entry.entity_id LIMIT @limit
            )
            SELECT entry.entity_id AS Id, entry.kind, entry.display_name AS Name{{state}}
            FROM page AS entry
            ORDER BY entry.entity_id
            """;
    }

    private sealed record DirectoryCursor(string Name, Guid Id);
    private sealed record DirectoryRow(Guid Id, string Kind, string Name, string? Subtitle, string SortName);
    private sealed record EntityCandidate(Guid Id, string Kind, string Name);
    private sealed record EntityRow(Guid Id, string Kind, string Name, string IdentityState);
}
