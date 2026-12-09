using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class CanonicalPreventionReads(NpgsqlDataSource dataSource)
{
    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/api/canonical/prevention", (string? type, string? after, int? limit,
            CanonicalPreventionReads reads, CancellationToken token) =>
            reads.BrowseAsync(type ?? "deports", after, limit ?? 24, token));
    }

    private async Task<IResult> BrowseAsync(string type, string? after, int limit, CancellationToken token)
    {
        if (type is not ("avis" or "deports") || limit is < 1 or > 100)
            return Results.BadRequest();

        var cursor = after is null ? null : Cursor.Read(type, after);
        if (after is not null && cursor is null)
            return Results.BadRequest();

        var sql = (type == "avis" ? Opinions : Recusals) + Page;
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = await connection.QueryAsync<MeasureRow>(new CommandDefinition(sql, new
        {
            afterDate = cursor?.Date.ToDateTime(TimeOnly.MinValue),
            afterId = cursor?.Id,
            limit = limit + 1
        }, commandTimeout: 2, cancellationToken: token));
        var groups = rows.GroupBy(row => row.Id, StringComparer.Ordinal).ToArray();
        var items = groups.Take(limit).Select(group =>
        {
            var measure = group.First();
            return new
            {
                measure.Id, measure.Title, measure.Number, measure.Date, measure.Outcome, measure.Scope,
                measure.TransferTo, measure.EffectiveAt, measure.Excerpt,
                sources = group.Select(row => new
                {
                    row.AssertionKind, row.Document, row.DocumentUrl, row.DocumentVersion, row.License, row.Locator,
                    observationKey = row.Id, row.OtherReferences, row.Producer, row.Source,
                    row.PublishedOn, row.CollectedAt, row.ProviderUpdatedAt
                }),
                measure.ReferenceUrl
            };
        }).ToArray();
        var next = groups.Length > limit
            ? new Cursor(items[^1].Date, items[^1].Id).Encode(type)
            : null;
        return Results.Ok(new { items, next });
    }

    private const string Opinions = """
        WITH measures AS (
            SELECT proof.external_id AS id, proof.id AS proof_id, NULL::bigint AS archive_proof_id,
                   opinion.opinion_on AS date, opinion.opinion_number AS number, opinion.category AS title,
                   opinion.outcome, NULL::text AS scope, NULL::text AS transfer_to, NULL::date AS effective_at,
                   NULL::text AS excerpt, opinion.reference_url
            FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.source = 'ethics'
        )
        """;

    // The register sets the coverage. The exact JORF article supplies only the documented scope and transfer.
    private const string Recusals = """
        WITH archive AS (
            SELECT proof.external_id, proof.document_references AS verified_decree_links, detail.*
            FROM read_model.prevention_proof AS proof
            JOIN ingestion.recusal_observation AS detail ON detail.observation_id = proof.id
            WHERE proof.source = 'recusals-stock'
        ), measures AS (
            SELECT proof.external_id AS id, proof.id AS proof_id, archive.observation_id AS archive_proof_id,
                   register.signed_on AS date, register.act_number AS number, register.role AS title,
                   NULL::text AS outcome, archive.scope, archive.transfer_to, archive.effective_on AS effective_at,
                   archive.excerpt, coalesce(archive.reference_url, register.reference_url) AS reference_url
            FROM read_model.prevention_proof AS proof
            JOIN ingestion.recusal_observation AS register ON register.observation_id = proof.id
            LEFT JOIN archive ON (archive.external_id, archive.act_number, archive.signed_on)
                              = (proof.external_id, register.act_number, register.signed_on)
                              AND register.reference_url = ANY(archive.verified_decree_links)
            WHERE proof.source = 'recusals'
        )
        """;

    private const string Page = """

        , page AS MATERIALIZED (
            SELECT * FROM measures
            WHERE @afterDate::date IS NULL OR date < @afterDate::date
               OR (date = @afterDate::date AND id COLLATE "C" > @afterId::text COLLATE "C")
            ORDER BY date DESC, id COLLATE "C"
            LIMIT @limit
        )
        SELECT page.id, page.date, page.number, page.title, page.outcome, page.scope, page.transfer_to AS TransferTo,
               page.effective_at AS EffectiveAt, page.excerpt, page.reference_url AS ReferenceUrl,
               batch.source, proof.locator, proof.assertion_kind AS AssertionKind,
               proof.document_references AS OtherReferences, document.title AS Document, document.url AS DocumentUrl,
               document.version AS DocumentVersion, document.producer, document.license,
               document.published_on AS PublishedOn, document.collected_at AS CollectedAt,
               document.provider_updated_at AS ProviderUpdatedAt
        FROM page
        -- Both proof IDs were selected from public source editions in measures.
        JOIN ingestion.observation AS proof ON proof.id IN (page.proof_id, page.archive_proof_id)
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document
            ON (document.source, document.id) = (batch.source, coalesce(linked.document_id, batch.document_id))
        ORDER BY page.date DESC, page.id COLLATE "C", batch.source DESC
        """;

    private sealed record Cursor(DateOnly Date, string Id)
    {
        private const string DatePattern = "yyyy-MM-dd";

        public string Encode(string type) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(
            string.Join('/', type, Date.ToString(DatePattern, CultureInfo.InvariantCulture), Id)));

        public static Cursor? Read(string type, string value)
        {
            if (value.Length is 0 or > 512)
                return null;

            try
            {
                var parts = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(value)).Split('/');
                var prefix = type == "avis" ? "ethics:" : "recusals:";
                return parts.Length == 3 && parts[0] == type && parts[2].StartsWith(prefix, StringComparison.Ordinal)
                    && parts[2].All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-')
                    && DateOnly.TryParseExact(parts[1], DatePattern, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    ? new Cursor(date, parts[2]) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    private sealed class MeasureRow
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Number { get; set; } = "";
        public DateOnly Date { get; set; }
        public string? Outcome { get; set; }
        public string? Scope { get; set; }
        public string? TransferTo { get; set; }
        public DateOnly? EffectiveAt { get; set; }
        public string? Excerpt { get; set; }
        public string ReferenceUrl { get; set; } = "";
        public string Source { get; set; } = "";
        public string Producer { get; set; } = "";
        public string Document { get; set; } = "";
        public string DocumentUrl { get; set; } = "";
        public string DocumentVersion { get; set; } = "";
        public string License { get; set; } = "";
        public string AssertionKind { get; set; } = "";
        public string Locator { get; set; } = "";
        public string[] OtherReferences { get; set; } = [];
        public DateOnly? PublishedOn { get; set; }
        public DateTime CollectedAt { get; set; }
        public DateTime? ProviderUpdatedAt { get; set; }
    }
}
