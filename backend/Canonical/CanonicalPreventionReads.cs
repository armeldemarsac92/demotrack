using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalPreventionReads
{
    public static void Map(WebApplication app, RouteGroupBuilder routes)
    {
        routes.MapGet("/prevention", (string? type, string? after, int? limit, NpgsqlDataSource dataSource, CancellationToken token) =>
            BrowseAsync(dataSource, type ?? "deports", after, limit ?? 24, token));
        app.MapGet("/api/prevention", (string? type, int? page, int? pageSize, NpgsqlDataSource dataSource, CancellationToken token) =>
            LegacyAsync(dataSource, type ?? "deports", page ?? 1, pageSize ?? 25, token));
    }

    internal static async Task<IResult> BrowseAsync(NpgsqlDataSource dataSource, string type, string? after, int limit, CancellationToken token)
    {
        if (type is not ("avis" or "deports") || limit is < 1 or > 100)
            return Results.BadRequest();
        var cursor = after is null ? null : Cursor.Read(type, after);
        if (after is not null && cursor is null)
            return Results.BadRequest();
        var items = await ReadAsync(dataSource, type, cursor, 0, limit + 1, token);
        var next = items.Length > limit ? new Cursor(items[limit - 1].Date, items[limit - 1].Id).Encode(type) : null;
        return Results.Ok(new { items = items.Take(limit), next });
    }

    internal static async Task<IResult> LegacyAsync(NpgsqlDataSource dataSource, string type, int page, int pageSize, CancellationToken token)
    {
        if (type is not ("avis" or "deports") || page is < 1 or > 2000 || pageSize is < 1 or > 100)
            return Results.BadRequest();
        var items = await ReadAsync(dataSource, type, null, (page - 1) * pageSize, pageSize + 1, token);
        return Results.Ok(new { items = items.Take(pageSize), page, pageSize, hasMore = items.Length > pageSize });
    }

    private static async Task<Measure[]> ReadAsync(NpgsqlDataSource dataSource, string type, Cursor? cursor, int offset, int limit,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var groups = "[]";
        if (type == "deports")
        {
            var references = await connection.QueryAsync<RecusalActReference>(new CommandDefinition(
                RecusalActReference.PublicReferences, transaction: transaction, commandTimeout: 2, cancellationToken: token));
            groups = JsonSerializer.Serialize(RecusalActReference.Group(references).Select((group, index) => new
            {
                ordinal = index,
                proof_ids = group.Select(item => item.ProofId),
                act_key = string.Join('/', group.SelectMany(item => item.Keys()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            }));
        }
        var rows = await connection.QueryAsync<MeasureRow>(new CommandDefinition((type == "avis" ? Opinions : Recusals) + Page, new
        {
            groups,
            afterDate = cursor?.Date.ToDateTime(TimeOnly.MinValue),
            afterId = cursor?.Id,
            offset,
            limit
        }, transaction, commandTimeout: 2, cancellationToken: token));
        await transaction.CommitAsync(token);
        return rows.GroupBy(row => row.Id, StringComparer.Ordinal).Select(group =>
        {
            var measure = group.First();
            var sources = group.Select(row => new MeasureSource(row.DocumentId ?? row.ObservationKey, row.DocumentId is not null, row.Document, row.DocumentUrl, row.DocumentVersion,
                row.License, row.Locator, row.ObservationKey, row.OtherReferences, row.Producer, row.Source, row.PublishedOn,
                row.CollectedAt, row.ProviderUpdatedAt, row.AssertionKind, row.RecordUrl, row.ProofExcerpt, type == "avis" ? "ethics-opinion" : "recusal",
                row.DocumentExternalId, row.Sha256, row.ProofScope, row.ProofTransferTo, row.ProofEffectiveAt,
                row.Revision, row.ObservedOn)).ToArray();
            return new Measure(measure.Id, measure.Title, measure.Number, measure.Date, measure.Outcome, measure.Scope, measure.TransferTo,
                measure.EffectiveAt, measure.Excerpt, measure.ReferenceUrl, measure.Locator, sources);
        }).ToArray();
    }

    private const string Opinions = """
        WITH measures AS (
            SELECT proof.external_id AS id, ARRAY[proof.id] AS proof_ids, opinion.opinion_on AS date,
                   opinion.opinion_number AS number, opinion.category AS title, opinion.outcome,
                   NULL::text AS scope, NULL::text AS transfer_to, NULL::date AS effective_at,
                   NULL::text AS excerpt, opinion.reference_url
            FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.kind = 'ethics_opinion'
        )
        """;

    // Each adapter has verified the reference against its own document.
    private const string Recusals = """
        WITH facts AS (
            SELECT proof.external_id, proof.id, detail.*, resolved.ordinal, resolved.act_key
            FROM jsonb_to_recordset(CAST(@groups AS jsonb)) AS resolved(ordinal integer, proof_ids bigint[], act_key text)
            JOIN read_model.prevention_proof AS proof ON proof.id = ANY(resolved.proof_ids)
            JOIN ingestion.recusal_observation AS detail ON detail.observation_id = proof.id
            WHERE proof.kind = 'recusal'
        ), grouped AS (
            SELECT act_number AS number, signed_on AS date, act_key,
                   array_agg(id) AS proof_ids,
                   (array_agg(role ORDER BY article_id NULLS FIRST, id DESC))[1] AS title,
                   (array_agg(scope ORDER BY id DESC) FILTER (WHERE scope IS NOT NULL))[1] AS scope,
                   (array_agg(transfer_to ORDER BY id DESC) FILTER (WHERE transfer_to IS NOT NULL))[1] AS transfer_to,
                   (array_agg(effective_on ORDER BY id DESC) FILTER (WHERE effective_on IS NOT NULL))[1] AS effective_at,
                   (array_agg(excerpt ORDER BY id DESC) FILTER (WHERE excerpt IS NOT NULL))[1] AS excerpt,
                   (array_agg(reference_url ORDER BY article_id NULLS LAST, id DESC))[1] AS reference_url,
                   min(external_id) AS original_id
            FROM facts GROUP BY act_number, signed_on, ordinal, act_key
        ), measures AS (
            SELECT CASE WHEN count(*) OVER (PARTITION BY original_id) > 1 THEN original_id || ':' || encode(sha256(convert_to(date::text || ':' || act_key, 'UTF8')), 'hex')
                        ELSE original_id END AS id,
                   proof_ids, date, number, title, NULL::text AS outcome, scope, transfer_to, effective_at, excerpt, reference_url
            FROM grouped
        )
        """;

    private const string Page = """
        , page AS MATERIALIZED (
            SELECT * FROM measures
            WHERE @afterDate::date IS NULL OR date < @afterDate::date
               OR (date = @afterDate::date AND id COLLATE "C" > @afterId::text COLLATE "C")
            ORDER BY date DESC, id COLLATE "C"
            OFFSET @offset LIMIT @limit
        )
        SELECT page.id, page.date, page.number, page.title, page.outcome, page.scope, page.transfer_to AS TransferTo,
               page.effective_at AS EffectiveAt, page.excerpt, page.reference_url AS ReferenceUrl,
               batch.source, batch.revision, proof.observed_on AS ObservedOn, proof.locator,
               proof.external_id AS ObservationKey, proof.assertion_kind AS AssertionKind,
               proof.document_references AS OtherReferences, document.title AS Document, document.url AS DocumentUrl,
               document.version AS DocumentVersion, document.producer, document.license,
               document.published_on AS PublishedOn, document.collected_at AS CollectedAt,
               document.provider_updated_at AS ProviderUpdatedAt, document.external_id AS DocumentExternalId, document.sha256,
               ingestion.legacy_public_document_key(document.source, document.external_id, document.version, document.sha256) AS DocumentId,
               coalesce(recusal.reference_url, opinion.reference_url) AS RecordUrl, recusal.excerpt AS ProofExcerpt,
               recusal.scope AS ProofScope, recusal.transfer_to AS ProofTransferTo, recusal.effective_on AS ProofEffectiveAt
        FROM page
        JOIN ingestion.observation AS proof ON proof.id = ANY(page.proof_ids)
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.recusal_observation AS recusal ON recusal.observation_id = proof.id
        LEFT JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON (document.source, document.id) = (batch.source, coalesce(linked.document_id, batch.document_id))
        ORDER BY page.date DESC, page.id COLLATE "C", recusal.article_id NULLS LAST, proof.id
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
            catch (FormatException) { return null; }
        }
    }

    private sealed record Measure(string Id, string Title, string Number, DateOnly Date, string? Outcome, string? Scope,
        string? TransferTo, DateOnly? EffectiveAt, string? Excerpt, string ReferenceUrl, string Locator, MeasureSource[] Sources);

    private sealed record MeasureSource(string Id, bool PublicReference, string Document, string DocumentUrl, string DocumentVersion, string License,
        string Locator, string ObservationKey, string[] OtherReferences, string Producer, string Source, DateOnly? PublishedOn,
        DateTime CollectedAt, DateTime? ProviderUpdatedAt, string AssertionKind, string RecordUrl, string? Excerpt,
        string Nature, string ExternalId, string Sha256, string? Scope, string? TransferTo, DateOnly? EffectiveAt,
        long Revision, DateOnly? ObservedOn)
    {
        public string Connector => Source;
        public string Title => Document;
        public string Url => DocumentUrl;
        public DateOnly? PublishedAt => PublishedOn;
        public DateOnly? ObservedAt => ObservedOn;
        public DateTime? UpdatedAt => ProviderUpdatedAt;
        public string Version => DocumentVersion;
        public string[] References => OtherReferences;
        public string Dataset => Source switch
        {
            "recusals" => "Registre de prévention des conflits d’intérêts",
            "recusals-stock" => "JORF – Lois et décrets",
            _ => "Délibérations et avis"
        };
        public string? Filename => Source == RecusalArchiveObservations.Source ? DocumentVersion.Split(':')[0] : null;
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
        public string RecordUrl { get; set; } = "";
        public string? ProofExcerpt { get; set; }
        public string? ProofScope { get; set; }
        public string? ProofTransferTo { get; set; }
        public DateOnly? ProofEffectiveAt { get; set; }
        public DateOnly? ObservedOn { get; set; }
        public long Revision { get; set; }
        public string Source { get; set; } = "";
        public string Producer { get; set; } = "";
        public string Document { get; set; } = "";
        public string? DocumentId { get; set; }
        public string DocumentExternalId { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public string DocumentUrl { get; set; } = "";
        public string DocumentVersion { get; set; } = "";
        public string License { get; set; } = "";
        public string AssertionKind { get; set; } = "";
        public string Locator { get; set; } = "";
        public string ObservationKey { get; set; } = "";
        public string[] OtherReferences { get; set; } = [];
        public DateOnly? PublishedOn { get; set; }
        public DateTime CollectedAt { get; set; }
        public DateTime? ProviderUpdatedAt { get; set; }
    }
}
