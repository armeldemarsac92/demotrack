using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalSearch
{
    public static void Map(WebApplication app, RouteGroupBuilder canonical)
    {
        app.MapGet("/api/search", ([AsParameters] Query query, NpgsqlDataSource dataSource, HttpContext context,
            CancellationToken token) => SearchAsync(dataSource, context, query, true, token));
        canonical.MapGet("/search", ([AsParameters] Query query, NpgsqlDataSource dataSource, HttpContext context,
            CancellationToken token) => SearchAsync(dataSource, context, query, false, token));
    }

    private sealed record Query(string? Q, string? Kind, string? Source, Guid? After, int? Limit, int? Page, int? PageSize);

    private static async Task<IResult> SearchAsync(NpgsqlDataSource dataSource, HttpContext context, Query query,
        bool legacy, CancellationToken token)
    {
        context.Response.Headers.CacheControl = "no-store";
        var size = legacy ? query.PageSize ?? 25 : query.Limit ?? 24;
        var page = query.Page ?? 1;
        var text = query.Q?.Trim() ?? "";
        var needle = ObservationNames.Normalize(text);
        if (query.Q?.Length > 120 || text.Length > 0 && needle.Length == 0 ||
            query.Kind is not (null or "person" or "organization") ||
            query.Source is { } source && (source.Length is < 1 or > 80 ||
                source.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) ||
            size is < 1 or > 100 || page is < 1 or > 2000 ||
            query.After is not null && (legacy || query.Page is not null) ||
            context.Request.Query.Keys.Any(key => UnsupportedFilters.Contains(key, StringComparer.OrdinalIgnoreCase)))
            return Results.BadRequest(new { message = "Recherche ou type invalide." });

        var terms = needle.Length == 0 ? null :
            string.Join(" & ", needle.Split(' ').Distinct(StringComparer.Ordinal).Select(word => word + ":*"));
        var number = text.Length is 9 or 14 && text.All(char.IsAsciiDigit) ? text : null;
        var skip = (page - 1) * size;
        var args = new { query.Kind, query.Source, query.After, needle, terms, number, legacy, take = skip + size + 1, skip };
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        CommandDefinition Command(string sql, object? parameters = null) =>
            new(sql, parameters, transaction, commandTimeout: 15, cancellationToken: token);

        await connection.ExecuteAsync(Command("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_generic_plan"));
        // Walk old numbered links without loading a proof or a subtitle for each skipped hit.
        await connection.ExecuteAsync(Command("DECLARE hits NO SCROLL CURSOR FOR " + SearchSql(legacy), args));
        for (var remaining = skip; remaining > 0; remaining -= 2000)
            await connection.ExecuteAsync(Command(FormattableString.Invariant($"MOVE FORWARD {Math.Min(remaining, 2000)} FROM hits")));

        var hits = (await connection.QueryAsync<(Guid Id, Guid Matched)>(Command(
            FormattableString.Invariant($"FETCH FORWARD {size + 1} FROM hits")))).AsList();
        var rows = await connection.QueryAsync<Match>(Command(Details, new
        {
            ids = hits.Take(size).Select(hit => hit.Id).ToArray(),
            matches = hits.Take(size).Select(hit => hit.Matched).ToArray(),
            legacy
        }));
        await transaction.CommitAsync(token);

        var hasMore = hits.Count > size;
        if (legacy)
            return Results.Ok(new
            {
                items = rows.Select(row => new
                {
                    row.Id,
                    row.Kind,
                    row.Name,
                    row.Subtitle,
                    sources = new[] { row.Evidence }
                }),
                page,
                pageSize = size,
                hasMore
            });

        return Results.Ok(new
        {
            items = rows.Select(row => new
            {
                row.Id,
                row.Kind,
                row.Name,
                positions = Array.Empty<object>(),
                matchedFacts = new[] { row.Fact }
            }),
            next = hasMore ? hits[size - 1].Id : (Guid?)null
        });
    }

    private static readonly string[] UnsupportedFilters =
        ["career", "mode", "organizationId", "sector", "roleKind", "proofNature", "fromYear", "toYear"];

    private sealed record Match(Guid Id, string Kind, string Name, string Label, string Source, long Revision,
        string ProofKind, long EvidenceId, string AssertionKind, string ObservationKey, string Locator, string? ObservedOn,
        Array OtherReferences, string Producer, string Document, string DocumentUrl, string DocumentKey,
        string DocumentVersion, string DocumentSha256, string License, string? PublishedOn, DateTime CollectedAt,
        string? Subtitle, string? RecordUrl)
    {
        private string? Reference => CanonicalReads.Reference(ProofKind, Source, Revision, ObservationKey);
        public object Fact => new
        {
            EvidenceId,
            Label,
            Source,
            Revision,
            AssertionKind,
            ObservationKey,
            Locator,
            ObservedOn,
            OtherReferences,
            Producer,
            Document,
            DocumentUrl,
            DocumentKey,
            DocumentVersion,
            DocumentSha256,
            License,
            PublishedOn,
            CollectedAt,
            RecordUrl,
            sourceReference = Reference
        };

        public object Evidence => new
        {
            id = Reference ?? ObservationKey,
            publicReference = Reference is not null,
            Producer,
            dataset = Source,
            title = Document,
            externalId = DocumentKey,
            ObservationKey,
            url = DocumentUrl,
            version = DocumentVersion,
            License,
            CollectedAt,
            publishedAt = PublishedOn,
            observedAt = ObservedOn,
            Locator,
            RecordUrl,
            references = RecordUrl is null ? OtherReferences : Array.Empty<string>(),
            nature = CanonicalReads.EvidenceNature(AssertionKind)
        };
    }

    // Sort candidate IDs before resolving them. A public alias contributes the
    // proof that matched the query, even when the displayed name is different.
    private static string SearchSql(bool legacy)
    {
        var order = legacy ? "priority, sort_name, " : "";
        return $$"""
            WITH current_revision AS MATERIALIZED (
                SELECT source, revision FROM read_model.directory_current_revision
            ), aliases AS MATERIALIZED (
                SELECT alias_id, canonical_id FROM read_model.search_alias
            ), alternatives AS MATERIALIZED (
                SELECT detail.observation_id
                FROM ingestion.organization_observation AS detail
                WHERE @terms::text IS NOT NULL AND (detail.published_acronym IS NOT NULL OR detail.acronym IS NOT NULL
                       OR detail.usage_name IS NOT NULL OR cardinality(detail.former_names) > 0)
                  AND EXISTS (
                      SELECT FROM unnest(detail.former_names || ARRAY[detail.acronym, detail.published_acronym, detail.usage_name]) AS extra(label)
                      CROSS JOIN LATERAL (SELECT read_model.search_label(extra.label) AS normalized OFFSET 0) AS alias
                      WHERE strpos(alias.normalized, @needle) > 0
                         OR to_tsvector('simple', alias.normalized) @@ to_tsquery('simple', @terms)
                  )
                UNION ALL
                SELECT observation_id FROM ingestion.organization_observation
                WHERE @number::text IS NOT NULL AND invalid_siret IS NOT TRUE
                  AND registry_identifiers && ARRAY['siren:' || @number, 'siret:' || @number]
                UNION ALL
                SELECT detail.observation_id FROM ingestion.legal_unit_observation AS unit
                JOIN ingestion.organization_observation AS detail USING (batch_id)
                WHERE unit.headquarters_siret = @number AND unit.outcome = 'checked'
                  AND detail.invalid_siret IS NOT TRUE AND detail.registry_identifiers = ARRAY['siren:' || unit.siren]
            ), matches AS MATERIALIZED (
                SELECT entry.entity_id
                FROM read_model.projected_identity AS entry
                WHERE (@kind::text IS NULL OR entry.kind = @kind) AND (@source::text IS NULL OR entry.source = @source)
                  AND (((entry.source, entry.revision) IN (SELECT source, revision FROM current_revision)) IS TRUE
                       OR entry.entity_id IN (SELECT entity_id FROM knowledge.organization_siren WHERE purpose = 'register'))
                  AND (@terms::text IS NULL OR strpos(entry.normalized_name, @needle) > 0
                       OR to_tsvector('simple', entry.normalized_name) @@ to_tsquery('simple', @terms)
                       OR entry.observation_id IN (SELECT observation_id FROM alternatives))
            ), candidates AS (
                SELECT entity_id AS id, entity_id AS matched FROM matches
                UNION ALL
                SELECT alias.canonical_id, alias.alias_id FROM aliases AS alias
                JOIN matches ON matches.entity_id = alias.alias_id WHERE alias.canonical_id <> alias.alias_id
            ), ordered AS (
                SELECT candidate.*,
                       CASE WHEN @legacy AND target.normalized_name = @needle THEN 0
                            WHEN @legacy AND starts_with(target.normalized_name, @needle) THEN 1 ELSE 2 END AS priority,
                       CASE WHEN @legacy THEN target.normalized_name ELSE '' END AS sort_name
                FROM candidates AS candidate
                LEFT JOIN read_model.projected_identity AS target ON @legacy AND target.entity_id = candidate.id
                WHERE (@after::uuid IS NULL OR candidate.id > @after)
                ORDER BY {{order}}candidate.id, (candidate.id = candidate.matched) DESC, candidate.matched
                OFFSET 0
            )
            SELECT DISTINCT ON ({{order}}hit.id) hit.id, hit.matched
            FROM ordered AS hit
            CROSS JOIN LATERAL (
                SELECT entry.observation_id
                FROM read_model.projected_identity AS entry
                JOIN read_model.projected_identity AS target ON target.entity_id = hit.id AND target.kind = entry.kind
                WHERE entry.entity_id = hit.matched
                  AND (target.entity_id = entry.entity_id OR CASE WHEN target.source = 'entreprises'
                      THEN read_model.search_registration(target.observation_id, target.source_entity_id)
                      ELSE ((target.source, target.revision) IN (SELECT source, revision FROM current_revision)) IS TRUE END)
                  AND CASE WHEN entry.source = 'entreprises' THEN read_model.search_registration(entry.observation_id, entry.source_entity_id)
                           ELSE ((entry.source, entry.revision) IN (SELECT source, revision FROM current_revision)) IS TRUE END
                  AND CASE WHEN entry.entity_id IN (SELECT alias_id FROM aliases) THEN EXISTS (
                          SELECT FROM read_model.resolve_public_graph_node(entry.entity_id) AS resolved
                          WHERE resolved.entity_id = hit.id
                      ) ELSE read_model.directory_source_proof_is_public(entry) END
                  AND EXISTS (
                      SELECT FROM ingestion.public_observation AS proof WHERE proof.id = entry.observation_id
                        AND NOT EXISTS (
                            SELECT FROM ingestion.observation_document AS linked
                            JOIN ingestion.withdrawn_document AS withdrawn ON withdrawn.id = linked.document_id
                            WHERE linked.observation_id = proof.id OFFSET 0
                        ) OFFSET 0
                  )
                LIMIT 1
            ) AS fact
            WHERE @skip = 0 OR (SELECT count(*) FROM matches) > @skip
            ORDER BY {{order}}hit.id, (hit.id = hit.matched) DESC, hit.matched
            LIMIT @take
            """;
    }

    private const string Details = """
        WITH page AS (
            SELECT selected.id, selected.matched, selected.ord, target.kind, target.display_name AS name
            FROM unnest(@ids::uuid[], @matches::uuid[]) WITH ORDINALITY AS selected(id, matched, ord)
            JOIN read_model.projected_identity AS target ON target.entity_id = selected.id
        )
        SELECT page.id, page.kind, page.name, entry.display_name AS label, entry.source, entry.revision,
               proof.kind AS ProofKind, proof.id AS EvidenceId, proof.assertion_kind AS AssertionKind, proof.external_id AS ObservationKey,
               proof.locator, proof.observed_on::text AS ObservedOn, proof.document_references AS OtherReferences,
               document.producer, document.title AS Document, document.url AS DocumentUrl,
               document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
               document.license, document.published_on::text AS PublishedOn, document.collected_at AS CollectedAt,
               CASE WHEN organization.organization_kind = 'directory_group' THEN 'Rubrique de l’annuaire'
                    WHEN page.kind = 'organization' THEN organization.original_type
                    WHEN @legacy THEN coalesce(role.title, read_model.directory_decision_subtitle(page.matched)) END AS Subtitle,
               CASE WHEN organization.organization_kind IN ('administrative_service', 'directory_group')
                    AND cardinality(proof.document_references) = 1 THEN proof.document_references[1] END AS RecordUrl
        FROM page
        JOIN read_model.projected_identity AS entry ON entry.entity_id = page.matched
        LEFT JOIN LATERAL (
            SELECT position.observation_id FROM read_model.projected_position AS position
            WHERE entry.kind = 'organization' AND entry.source IN ('biographies', 'ecologie-biographies', 'bercy-biographies', 'hatvp')
              AND (position.organization_id, position.source, position.revision) =
                  (entry.entity_id, entry.source, entry.revision)
              AND (entry.source <> 'hatvp' OR position.source_record_id = entry.source_record_id)
              AND read_model.career_position_is_public(position.observation_id)
            ORDER BY position.observation_id LIMIT 1
        ) AS founding ON true
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.public_observation WHERE id = coalesce(founding.observation_id, entry.observation_id)
            LIMIT 1
        ) AS proof
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON (document.source, document.id) =
            (entry.source, coalesce(linked.document_id, entry.document_id))
        LEFT JOIN ingestion.organization_observation AS organization ON organization.observation_id = entry.observation_id
        LEFT JOIN LATERAL (
            SELECT position.title
            FROM read_model.position AS position
            WHERE @legacy AND page.kind = 'person' AND position.person_id = page.matched
              AND ((position.source, position.revision) IN (SELECT source, revision FROM read_model.directory_current_revision)) IS TRUE
            ORDER BY position.effective_from DESC NULLS LAST, position.observation_id LIMIT 1
        ) AS role ON true
        ORDER BY page.ord
        """;
}
