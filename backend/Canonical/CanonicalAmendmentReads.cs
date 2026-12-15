using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal static partial class CanonicalParliamentReads
{
    private static void MapAmendments(WebApplication app, RouteGroupBuilder routes)
    {
        routes.MapGet("/amendments", (string? source, int? year, string? text, long? after, string? edition, int? limit,
            NpgsqlDataSource dataSource, CancellationToken token) =>
            AmendmentsAsync(dataSource, null, null, source, year, text, after, edition, limit, null, token));

        routes.MapGet("/entities/{id:guid}/amendments", (Guid id, string? source, int? year, string? text,
            long? after, string? edition, int? limit, int? page, NpgsqlDataSource dataSource, CancellationToken token) =>
            AmendmentsAsync(dataSource, id, null, source, year, text, after, edition, limit, page, token));

        app.MapGet("/api/persons/{id}/amendments", (string id, int? page, int? pageSize, HttpResponse response,
            NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            if (!ValidPersonKey(id))
                return Task.FromResult<IResult>(Results.BadRequest(new { message = "Identifiant invalide." }));

            var (uuid, sourceId) = PersonKey(id);
            return AmendmentsAsync(dataSource, uuid, sourceId, null, null, null, null, null, pageSize ?? 25, page ?? 1, token);
        });

        routes.MapGet("/amendments/{source}/{id}", async (string source, string id, NpgsqlDataSource dataSource,
            CancellationToken token) =>
        {
            if (!AmendmentSource(source) || !ValidKey(id))
                return Results.BadRequest();

            var rows = await CanonicalDirectoryReads.ReadRowsAsync<AmendmentRow>(dataSource, AmendmentDetail, new { source, id }, token);
            return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
        });

        routes.MapGet("/amendments/{source}/{id}/authors", async (string source, string id, string? after, string? edition,
            int? limit, NpgsqlDataSource dataSource, CancellationToken token) =>
        {
            if (!AmendmentSource(source) || !ValidKey(id) || (after is not null && !ValidKey(after))
                || !ValidAmendmentPage(after is not null, edition, limit))
                return Results.BadRequest();

            var size = limit ?? 25;
            var (scope, rows) = await ReadPageAsync<AuthorRow>(dataSource, AmendmentAuthors, new
            {
                source,
                id,
                after = after ?? "",
                edition,
                limit = size + 1,
                cursorScope = JsonSerializer.Serialize(new { source, id })
            }, nameof(AuthorRow.ActorKey), token);
            return PageResult(scope, rows, size, row => row.ActorKey);
        });
    }

    private static bool AmendmentSource(string source) =>
        source is AmendmentsConnector.AssembleeSource or AmendmentsConnector.SenatSource;

    private static bool ValidKey(string key) => key.Length <= 512 && !string.IsNullOrWhiteSpace(key) && !key.Contains('\0');

    private static bool ValidAmendmentPage(bool after, string? edition, int? limit) =>
        limit is not (< 1 or > 100) && (edition is null ? !after : edition.Length == 32 && edition.All(char.IsAsciiHexDigit));

    private static async Task<IResult> AmendmentsAsync(NpgsqlDataSource dataSource, Guid? id, string? sourceId, string? source,
        int? year, string? text, long? after, string? edition, int? limit, int? page, CancellationToken token)
    {
        if ((source is not null && !AmendmentSource(source)) || year is < 1 or > 9999 ||
            (text is not null && !ValidKey(text)) || after is < 1 || !ValidAmendmentPage(after.HasValue, edition, limit)
            || page is < 1 or > 2000 || (page.HasValue && after.HasValue))
            return Results.BadRequest(new { message = "Filtres ou pagination invalides." });

        var size = limit ?? (page.HasValue ? 24 : 25);
        var skip = ((page ?? 1) - 1) * size;
        var sql = id.HasValue || sourceId is not null ? PersonAmendments(page.HasValue, id is null)
            : text is null ? BrowseAllAmendments : BrowseTextAmendments;
        var (scope, rows) = await ReadPageAsync<AmendmentRow>(dataSource, sql, new
        {
            id,
            sourceId,
            source,
            year = year?.ToString(CultureInfo.InvariantCulture),
            text,
            after = after ?? 0,
            edition,
            limit = size + 1,
            skip,
            window = skip + size + 1,
            cursorScope = JsonSerializer.Serialize(new { id, source, year, text })
        }, nameof(AmendmentRow.EvidenceId), token);
        if (sourceId is null)
            return PageResult(scope, rows, size, row => (long?)row.EvidenceId);

        return scope.ResourceExists ? Results.Ok(new
        {
            items = rows.Take(size).Select(LegacyAmendment),
            page,
            pageSize = size,
            hasMore = rows.Count > size
        }) : Results.NotFound();
    }

    private static object LegacyAmendment(AmendmentRow row) => new
    {
        id = row.LegacyId,
        row.StableId,
        externalId = row.ProviderId,
        number = row.AmendmentNumber,
        textId = row.TextKey,
        status = row.Result,
        date = row.FiledOn,
        row.Role,
        sources = new[] { new
        {
            id = $"{row.Source}:{row.DocumentSha256}", row.Producer, dataset = row.Document,
            externalId = row.ProviderId, url = row.DocumentUrl, title = row.Document, collectedAt = row.CollectedAt,
            publishedAt = row.DocumentUpdatedAt,
            filename = row.Source == AmendmentsConnector.SenatSource ? AmendmentsConnector.AmeliEntry : row.DocumentVersion.Split(':', 2)[0],
            row.License, imported = true, sha256 = row.DocumentSha256, connector = row.Source, row.RecordUrl,
            locator = row.AuthorLocator, nature = "parliamentary-record"
        } }
    };

    private const string ScopeEditions = """
        WITH revisions AS MATERIALIZED (
            SELECT registry.source, registry.publication,
                   coalesce(accepted.revision, 0) AS accepted, coalesce(published.revision, 0) AS published
            FROM (VALUES ('assemblee', 'assemblee-amendments'), ('assemblee-archives', 'assemblee-amendments'),
                         ('senat', 'senat-amendments')) AS registry(source, publication)
            LEFT JOIN ingestion.source AS accepted ON accepted.key = registry.source
            LEFT JOIN knowledge.source_projection AS published ON published.source = registry.source
            WHERE @source::text IS NULL OR registry.publication = @source
        ), scope_editions AS MATERIALIZED (
            SELECT accepted.source, accepted.scope, accepted.revision AS accepted_revision,
                   coalesce(published.revision, 0) AS published_revision
            FROM ingestion.source_scope AS accepted
            LEFT JOIN knowledge.scope_projection AS published USING (source, scope)
            WHERE accepted.source IN (SELECT publication FROM revisions)
        )
        """;

    // Corrections can move a filing between years. A withdrawal can also revoke a single signature.
    private const string AmendmentEdition = """
        , publication AS (
            SELECT md5(@cursorScope::text || ':' || coalesce((
                SELECT string_agg(source || ':' || scope || ':' || accepted_revision::text || '-' || published_revision::text,
                                  ',' ORDER BY source, scope) FROM scope_editions
            ), '') || ':' || (
                SELECT string_agg(source || ':' || accepted::text || '-' || published::text, ',' ORDER BY source) FROM revisions
            ) || ':' || coalesce((
                SELECT string_agg(jsonb_build_array(source, scope, external_id)::text, ',' ORDER BY source, scope, external_id)
                FROM ingestion.withdrawal WHERE source IN (SELECT source FROM revisions UNION SELECT publication FROM revisions)
            ), '')) AS edition
        )
        """;

    private const string ActiveBatches = ScopeEditions + """
        , active_batches AS (
            SELECT batch.id, batch.source, batch.revision, document.sha256
            FROM scope_editions AS scope
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision)
                = (scope.source, scope.scope, scope.published_revision)
            JOIN ingestion.document AS document ON document.id = batch.document_id
            WHERE scope.accepted_revision = scope.published_revision
              AND (@year::text IS NULL OR scope.scope = @year)
              AND NOT EXISTS (
                  SELECT FROM ingestion.withdrawn_document AS withdrawal WHERE withdrawal.id = batch.document_id
              )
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
               amendment.legacy_id AS LegacyId, amendment.stable_id AS StableId, document.collected_at AS CollectedAt,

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
    private const string BrowsePrefix = ActiveBatches + AmendmentEdition + EditionScope + """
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

    private const string AmendmentAuthors = ScopeEditions + AmendmentEdition + EditionScope + ", " + FindAmendment + """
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

    private const string AmendmentCursor = """
        SELECT author.* FROM read_model.parliament_amendment_author AS author
        WHERE author.batch_id = active.id AND author.actor_key = person.actor_key AND author.amendment_id > @after
          AND (@text::text IS NULL OR EXISTS (
              SELECT FROM ingestion.parliament_amendment_observation AS candidate
              WHERE candidate.batch_id = author.batch_id AND candidate.observation_id = author.amendment_id
                AND candidate.text_key = @text
          ))
        ORDER BY author.amendment_id LIMIT @window
        """;

    private const string AmendmentByDate = """
        SELECT author.*, ordered.filed_on, ordered.legacy_id FROM (
            SELECT signature.amendment_id, act.filed_on, legacy.id COLLATE "C" AS legacy_id
            FROM ingestion.parliament_amendment_author AS signature
            JOIN ingestion.parliament_amendment_observation AS act ON (act.batch_id, act.observation_id) = (active.id, signature.amendment_id)
            CROSS JOIN LATERAL read_model.legacy_amendment_keys(active.source, active.sha256, act) AS legacy
            WHERE (signature.batch_id, signature.actor_key) = (active.id, person.actor_key)
              AND (@text::text IS NULL OR act.text_key = @text)
            ORDER BY act.filed_on DESC, legacy_id OFFSET 0
        ) AS ordered
        CROSS JOIN LATERAL (
            SELECT * FROM read_model.parliament_amendment_author
            WHERE (batch_id, amendment_id, actor_key) = (active.id, ordered.amendment_id, person.actor_key) LIMIT 1
        ) AS author
        ORDER BY ordered.filed_on DESC, ordered.legacy_id LIMIT @window
        """;

    private static string PersonAmendments(bool numbered, bool bySource) => ActiveBatches + PersonMembers(bySource) +
        AmendmentEdition + PersonEdition + """
        , matched AS MATERIALIZED (
            SELECT * FROM (
                SELECT DISTINCT ON (author.amendment_id) author.*
                FROM edition_scope AS request JOIN active_batches AS active ON request.matches
                JOIN entity_scope AS anchor ON true JOIN people AS person
                  ON person.anchor_id = anchor.entity_id AND person.publication = active.source
                CROSS JOIN LATERAL (
        """ + (numbered ? AmendmentByDate : AmendmentCursor) + """
                ) AS author
                ORDER BY author.amendment_id, author.actor_key
            ) AS distinct_authors
            ORDER BY
        """ + (numbered ? " filed_on DESC, legacy_id " : " amendment_id ") + """
            LIMIT @limit OFFSET @skip
        ), amendment AS MATERIALIZED (
            SELECT visible.* FROM matched
            CROSS JOIN LATERAL (
                SELECT * FROM read_model.parliament_amendment
                WHERE batch_id = matched.batch_id AND observation_id = matched.amendment_id LIMIT 1
            ) AS visible
        ), items AS (

        """ + AmendmentFields + """
        , matched.actor_key AS ActorKey, matched.role, matched.external_id AS AuthorEvidenceKey, matched.locator AS AuthorLocator,
          matched.provider_rank AS ProviderRank

        """ + AmendmentDocument + """
        JOIN matched ON matched.amendment_id = amendment.observation_id
        )
        SELECT request.edition, request.matches, EXISTS (SELECT FROM entity_scope) AS ResourceExists, item.*
        FROM edition_scope AS request LEFT JOIN items AS item ON true ORDER BY
        """ + (numbered ? " item.FiledOn DESC, item.LegacyId COLLATE \"C\"" : " item.EvidenceId");

    private sealed record AmendmentRow(long EvidenceId, Guid BatchId, string Source, long Revision, string PublicationScope,
        string ObservationKey, string ProviderId, string TextKey, string AmendmentNumber, DateOnly FiledOn, string? Result,
        string RecordUrl, string Locator, [property: JsonIgnore] string LegacyId, [property: JsonIgnore] string StableId,
        [property: JsonIgnore] DateTime CollectedAt, long DocumentId, string Producer, string Document, string DocumentUrl,
        string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License,
        string? ActorKey, string? Role, string? AuthorEvidenceKey, string? AuthorLocator, int? ProviderRank)
    {
        public string? SourceReference => AuthorEvidenceKey is null
            ? CanonicalReads.Reference("amendment", Source, Revision, ObservationKey)
            : CanonicalReads.Reference("amendment-author", Source, Revision, AuthorEvidenceKey);
    }

    private sealed record AuthorRow(string ActorKey, string Role, string ObservationKey, string Locator, int? ProviderRank, long AmendmentEvidenceId,
        string AmendmentKey, string Source, Guid BatchId, long Revision, string PublicationScope, long DocumentId, string Producer, string Document,
        string DocumentUrl, string DocumentKey, string DocumentVersion, string DocumentSha256, DateTime? DocumentUpdatedAt, string License)
    {
        public string? SourceReference => CanonicalReads.Reference("amendment-author", Source, Revision, ObservationKey);
    }
}
