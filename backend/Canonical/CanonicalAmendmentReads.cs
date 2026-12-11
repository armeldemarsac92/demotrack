using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalAmendmentReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        var routes = app.MapGroup("/api/canonical");
        routes.MapGet("/amendments", (string? source, int? year, string? text, long? after, string? edition, int? limit,
            CanonicalAmendmentReads reads, CancellationToken token) =>
            reads.BrowseAsync(null, source, year, text, after, edition, limit, token));

        routes.MapGet("/entities/{id:guid}/amendments", (Guid id, string? source, int? year, string? text,
            long? after, string? edition, int? limit, CanonicalAmendmentReads reads, CancellationToken token) =>
            reads.BrowseAsync(id, source, year, text, after, edition, limit, token));

        routes.MapGet("/amendments/{source}/{id}", (string source, string id, CanonicalAmendmentReads reads,
            CancellationToken token) => reads.DetailAsync(source, id, token));

        routes.MapGet("/amendments/{source}/{id}/authors", (string source, string id, string? after, string? edition,
            int? limit, CanonicalAmendmentReads reads, CancellationToken token) =>
            reads.BrowseAuthorsAsync(source, id, after, edition, limit, token));
    }

    private async Task<IResult> BrowseAsync(Guid? id, string? source, int? year, string? text, long? after,
        string? edition, int? limit, CancellationToken token)
    {
        if ((source is not null && !ValidSource(source)) || year is < 1 or > 9999
            || (text is not null && !ValidKey(text)) || after is < 1 || !ValidPage(after.HasValue, edition, limit))
        {
            return Results.BadRequest();
        }

        var size = limit ?? 25;
        var sql = id.HasValue ? PersonAmendments : text is null ? BrowseAllAmendments : BrowseTextAmendments;
        var parameters = new
        {
            id, source, year = year?.ToString(CultureInfo.InvariantCulture), text,
            after = after ?? 0, edition, limit = size + 1,
            cursorScope = JsonSerializer.Serialize(new { id, source, year, text })
        };
        return await ReadPageAsync<AmendmentRow, long?>(sql, parameters, nameof(AmendmentRow.EvidenceId), size,
            row => row.EvidenceId, token);
    }

    private async Task<IResult> DetailAsync(string source, string id, CancellationToken token)
    {
        if (!ValidSource(source) || !ValidKey(id))
        {
            return Results.BadRequest();
        }

        await using var connection = await dataSource.OpenConnectionAsync(token);
        var row = await connection.QuerySingleOrDefaultAsync<AmendmentRow>(Command(AmendmentDetail,
            new { source, id }, token));
        return row is null ? Results.NotFound() : Results.Ok(row);
    }

    private async Task<IResult> BrowseAuthorsAsync(string source, string id, string? after, string? edition,
        int? limit, CancellationToken token)
    {
        if (!ValidSource(source) || !ValidKey(id) || (after is not null && !ValidKey(after))
            || !ValidPage(after is not null, edition, limit))
        {
            return Results.BadRequest();
        }

        var size = limit ?? 25;
        var parameters = new
        {
            source, id, after = after ?? "", edition, limit = size + 1,
            cursorScope = JsonSerializer.Serialize(new { source, id })
        };
        return await ReadPageAsync<AuthorRow, string>(AmendmentAuthors, parameters, nameof(AuthorRow.ActorKey), size,
            row => row.ActorKey, token);
    }

    private static bool ValidKey(string key) => key.Length <= 512 && !string.IsNullOrWhiteSpace(key) && !key.Contains('\0');

    private static bool ValidSource(string source) => source is AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource;

    private static bool ValidPage(bool hasCursor, string? edition, int? limit) =>
        limit is not (< 1 or > 100) && (edition is null ? !hasCursor : edition.Length == 32 && edition.All(char.IsAsciiHexDigit));

    private async Task<IResult> ReadPageAsync<T, TKey>(string sql, object parameters, string splitOn, int size,
        Func<T, TKey> cursor, CancellationToken token) where T : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var page = (await connection.QueryAsync<PageScope, T?, (PageScope Scope, T? Item)>(Command(sql, parameters, token),
            static (scope, item) => (scope, item), splitOn)).AsList();
        var scope = page[0].Scope;
        if (!scope.Matches)
        {
            return Results.Conflict(new { scope.Edition });
        }

        if (!scope.ResourceExists)
        {
            return Results.NotFound();
        }

        var items = page.Select(row => row.Item).OfType<T>().ToList();
        return Results.Ok(new { items = items.Take(size), next = items.Count > size ? cursor(items[size - 1]) : default, scope.Edition });
    }

    private static CommandDefinition Command(string sql, object parameters, CancellationToken token) =>
        new(sql, parameters, commandTimeout: 2, cancellationToken: token);

    private const string ScopeEditions = """
        WITH scope_editions AS (
            SELECT accepted.source, accepted.scope, accepted.revision AS accepted_revision,
                   coalesce(published.revision, 0) AS published_revision
            FROM ingestion.source_scope AS accepted
            LEFT JOIN knowledge.scope_projection AS published USING (source, scope)
            WHERE accepted.source IN ('assemblee-amendments', 'senat-amendments')
              AND (@source::text IS NULL OR accepted.source = @source)
        )
        """;

    private const string ActiveBatches = ScopeEditions + """
        , active_batches AS (
            SELECT batch.id, batch.source, batch.revision
            FROM scope_editions AS scope
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                = (scope.source, scope.scope, scope.published_revision)
            WHERE scope.accepted_revision = scope.published_revision
              AND (@year::text IS NULL OR scope.scope = @year)
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = batch.document_id
              )
        )
        """;

    // Scope changes can move a stable amendment ID between years, so the edition covers all years for the source.
    private const string EditionScope = """
        , edition_scope AS MATERIALIZED (
            SELECT edition, @edition::text IS NULL OR edition = @edition AS matches
            FROM (
                SELECT md5(@cursorScope::text || ':' || coalesce(string_agg(
                    source || ':' || scope || ':' || accepted_revision::text || '-' || published_revision::text,
                    ',' ORDER BY source, scope), '')) AS edition
                FROM scope_editions
            ) AS current_edition
        )
        """;

    private const string DocumentFields = """
        document.id AS DocumentId, document.producer, document.title AS Document, document.url AS DocumentUrl,
        document.external_id AS DocumentKey, document.version AS DocumentVersion, document.sha256 AS DocumentSha256,
        document.provider_updated_at AS DocumentUpdatedAt, document.license
        """;

    private const string AmendmentFields = """
        SELECT amendment.observation_id AS EvidenceId, amendment.batch_id AS BatchId, amendment.source, amendment.revision,
               amendment.publication_scope AS PublicationScope, amendment.external_id AS ObservationKey,
               amendment.provider_id AS ProviderId, amendment.text_key AS TextKey, amendment.amendment_number AS AmendmentNumber,
               amendment.filed_on AS FiledOn, amendment.result, amendment.record_url AS RecordUrl, amendment.locator,

        """ + DocumentFields;

    private const string NoAuthorFields = """
        , NULL::text AS ActorKey, NULL::text AS Role, NULL::text AS AuthorEvidenceKey, NULL::text AS AuthorLocator,
          NULL::integer AS ProviderRank

        """;

    private const string AmendmentDocument = """
        FROM amendment
        JOIN ingestion.document AS document ON document.id = amendment.document_id

        """;

    // Drive the keyset page from the batch index and check public proof before applying the limit.
    private const string BrowsePrefix = ActiveBatches + EditionScope + """
        , amendment AS MATERIALIZED (
            SELECT visible.*
            FROM edition_scope AS request
            JOIN active_batches AS active ON request.matches
            CROSS JOIN LATERAL (
                SELECT visible.*
                FROM ingestion.parliament_amendment_observation AS candidate
                CROSS JOIN LATERAL (
                    SELECT * FROM read_model.parliament_amendment
                    WHERE batch_id = candidate.batch_id AND observation_id = candidate.observation_id AND source = active.source
                    LIMIT 1
                ) AS visible
                WHERE candidate.batch_id = active.id AND candidate.observation_id > @after

        """;

    private const string BrowseSuffix = """
                ORDER BY candidate.observation_id LIMIT @limit
            ) AS visible
            ORDER BY visible.observation_id LIMIT @limit
        ), items AS (

        """ + AmendmentFields + NoAuthorFields + AmendmentDocument + """
        )
        SELECT request.edition, request.matches, true AS ResourceExists, item.*
        FROM edition_scope AS request
        LEFT JOIN items AS item ON true
        ORDER BY item.EvidenceId
        """;

    private const string BrowseAllAmendments = BrowsePrefix + BrowseSuffix;
    private const string BrowseTextAmendments = BrowsePrefix + "AND candidate.text_key = @text\n" + BrowseSuffix;

    private const string FindAmendment = """
        amendment AS MATERIALIZED (
            SELECT visible.*
            FROM ingestion.parliament_amendment_latest AS latest
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_amendment
                WHERE batch_id = latest.batch_id AND observation_id = latest.observation_id AND source = latest.source
                LIMIT 1
            ) AS visible
            WHERE latest.source = @source AND latest.amendment_key = @id
        )

        """;

    private const string AmendmentDetail = "WITH " + FindAmendment + AmendmentFields + NoAuthorFields + AmendmentDocument;

    private const string AmendmentAuthors = ScopeEditions + EditionScope + ", " + FindAmendment + """
        , items AS (
            SELECT author.actor_key AS ActorKey, author.role, author.external_id AS ObservationKey, author.locator,
                   author.provider_rank AS ProviderRank,
                   amendment.observation_id AS AmendmentEvidenceId, amendment.external_id AS AmendmentKey,
                   amendment.source, amendment.batch_id AS BatchId, amendment.revision, amendment.publication_scope AS PublicationScope,

        """ + DocumentFields + """

            FROM amendment
            JOIN edition_scope AS request ON request.matches
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_amendment_author
                WHERE batch_id = amendment.batch_id AND amendment_id = amendment.observation_id AND actor_key > @after
                ORDER BY actor_key LIMIT @limit
            ) AS author
            JOIN ingestion.document AS document ON document.id = amendment.document_id
        )
        SELECT request.edition, request.matches, EXISTS (SELECT FROM amendment) AS ResourceExists, item.*
        FROM edition_scope AS request
        LEFT JOIN items AS item ON true
        ORDER BY item.ActorKey
        """;

    private const string PersonAmendments = ActiveBatches + EditionScope + """
        , entity_scope AS (
            SELECT requested.entity_id, coalesce(link.canonical_id, requested.entity_id) AS canonical_id
            FROM read_model.identity AS requested
            LEFT JOIN LATERAL (
                SELECT canonical_id FROM read_model.identity_link
                WHERE alias_id = requested.entity_id AND method = 'exact_provider_id'
                LIMIT 1
            ) AS link ON true
            WHERE requested.entity_id = @id AND requested.kind = 'person'
        ), entity_members AS (
            SELECT entity_id FROM entity_scope
            UNION
            SELECT canonical_id FROM entity_scope
            UNION
            SELECT link.alias_id
            FROM entity_scope
            JOIN read_model.identity_link AS link ON link.canonical_id = entity_scope.canonical_id
                AND link.method = 'exact_provider_id'
        ), actor_keys AS (
            SELECT DISTINCT chamber.amendment_source, visible.source_entity_id AS actor_key
            FROM entity_members AS member
            CROSS JOIN LATERAL (
                SELECT source, source_entity_id FROM read_model.identity
                WHERE entity_id = member.entity_id AND kind = 'person' LIMIT 1
            ) AS visible
            JOIN (VALUES ('assemblee', 'assemblee-amendments'), ('assemblee-archives', 'assemblee-amendments'),
                         ('senat', 'senat-amendments')) AS chamber(actor_source, amendment_source)
                ON chamber.actor_source = visible.source
        ), matched AS MATERIALIZED (
            SELECT DISTINCT ON (author.amendment_id) author.*
            FROM edition_scope AS request
            JOIN actor_keys AS actor ON request.matches
            JOIN active_batches AS active ON active.source = actor.amendment_source
            CROSS JOIN LATERAL (
                SELECT author.* FROM read_model.parliament_amendment_author AS author
                WHERE author.batch_id = active.id AND author.actor_key = actor.actor_key AND author.amendment_id > @after
                  AND (@text::text IS NULL OR EXISTS (
                      SELECT FROM ingestion.parliament_amendment_observation AS candidate
                      WHERE candidate.batch_id = author.batch_id AND candidate.observation_id = author.amendment_id
                        AND candidate.text_key = @text
                  ))
                ORDER BY author.amendment_id LIMIT @limit
            ) AS author
            ORDER BY author.amendment_id, author.actor_key LIMIT @limit
        ), amendment AS (
            SELECT visible.* FROM matched
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_amendment
                WHERE batch_id = matched.batch_id AND observation_id = matched.amendment_id
                LIMIT 1
            ) AS visible
        ), items AS (

        """ + AmendmentFields + """
        , matched.actor_key AS ActorKey, matched.role, matched.external_id AS AuthorEvidenceKey, matched.locator AS AuthorLocator,
          matched.provider_rank AS ProviderRank

        """ + AmendmentDocument + """
        JOIN matched ON matched.amendment_id = amendment.observation_id
        )
        SELECT request.edition, request.matches, EXISTS (SELECT FROM entity_scope) AS ResourceExists, item.*
        FROM edition_scope AS request
        LEFT JOIN items AS item ON true
        ORDER BY item.EvidenceId
        """;

    private sealed record PageScope(string Edition, bool Matches, bool ResourceExists);

    private sealed record AmendmentRow(long EvidenceId, Guid BatchId, string Source, long Revision, string PublicationScope,
        string ObservationKey, string ProviderId, string TextKey, string AmendmentNumber, DateOnly FiledOn, string? Result,
        string RecordUrl, string Locator, long DocumentId, string Producer, string Document, string DocumentUrl,
        string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License,
        string? ActorKey, string? Role, string? AuthorEvidenceKey, string? AuthorLocator, int? ProviderRank);

    private sealed record AuthorRow(string ActorKey, string Role, string ObservationKey, string Locator, int? ProviderRank, long AmendmentEvidenceId,
        string AmendmentKey, string Source, Guid BatchId, long Revision, string PublicationScope, long DocumentId, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License);
}
