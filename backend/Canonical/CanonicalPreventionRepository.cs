using Dapper;
using Npgsql;

namespace Demotrack.Canonical;

internal static class CanonicalPreventionRepository
{
    internal static async Task<Measure[]> ReadAsync(NpgsqlDataSource dataSource, string type,
        CanonicalPreventionReads.Cursor? cursor, int offset, int limit, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var rows = await connection.QueryAsync<MeasureRow>(new CommandDefinition((type == "avis" ? Opinions : Recusals) + Page, new
        {
            afterDate = cursor?.Date.ToDateTime(TimeOnly.MinValue),
            afterId = cursor?.Id,
            offset,
            limit
        }, commandTimeout: 2, cancellationToken: token));
        return rows.GroupBy(row => row.Id, StringComparer.Ordinal).Select(group =>
        {
            var measure = group.First();
            var sources = group.Select(row => new MeasureSource(row.DocumentId ?? row.ObservationKey, row.DocumentId is not null, row.Document, row.DocumentUrl, row.DocumentVersion,
                row.License, row.Locator, row.ObservationKey, row.OtherReferences, row.Producer, row.Source, row.PublishedOn,
                row.CollectedAt, row.ProviderUpdatedAt, row.AssertionKind, row.RecordUrl, row.ProofExcerpt, type == "avis" ? "ethics-opinion" : "recusal",
                row.DocumentExternalId, row.Sha256, row.ProofScope, row.ProofTransferTo, row.ProofEffectiveAt,
                row.Revision, row.ObservedOn, row.ProofRole)).ToArray();
            return new Measure(measure.Id, measure.Title, measure.Number, measure.Date, measure.Outcome, measure.Scope, measure.TransferTo,
                measure.EffectiveAt, measure.Excerpt, measure.ReferenceUrl, measure.Locator, sources);
        }).ToArray();
    }

    private const string Opinions = """
        WITH measures AS (
            SELECT proof.external_id AS id, proof.id AS representative, ARRAY[proof.id] AS proof_ids, opinion.opinion_on AS date,
                   opinion.opinion_number AS number, opinion.category AS title, opinion.outcome,
                   NULL::text AS scope, NULL::text AS transfer_to, NULL::date AS effective_at,
                   NULL::text AS excerpt, opinion.reference_url
            FROM read_model.prevention_proof AS proof
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
            WHERE proof.kind = 'ethics_opinion'
        )
        """;

    private const string Recusals = """
        WITH measures AS (
            SELECT decision.measure_id AS id, decision.representative, decision.proof_ids, detail.signed_on AS date,
                   detail.act_number AS number, office.role AS title, NULL::text AS outcome,
                   detail.scope, detail.transfer_to, detail.effective_on AS effective_at,
                   detail.excerpt, detail.reference_url
            FROM read_model.resolved_recusal decision
            JOIN ingestion.recusal_observation detail ON detail.observation_id = decision.representative
            JOIN ingestion.recusal_observation office ON office.observation_id = decision.office_proof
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
               coalesce(document.public_key,
                   ingestion.legacy_public_document_key(document.source, document.external_id, document.version, document.sha256)) AS DocumentId,
               coalesce(recusal.reference_url, opinion.reference_url) AS RecordUrl, recusal.excerpt AS ProofExcerpt,
               recusal.role AS ProofRole, recusal.scope AS ProofScope, recusal.transfer_to AS ProofTransferTo, recusal.effective_on AS ProofEffectiveAt
        FROM page
        JOIN ingestion.observation AS proof ON proof.id = ANY(page.proof_ids)
        JOIN ingestion.batch AS batch ON batch.id = proof.batch_id
        LEFT JOIN ingestion.recusal_observation AS recusal ON recusal.observation_id = proof.id
        LEFT JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = proof.id
        LEFT JOIN ingestion.observation_document AS linked ON linked.observation_id = proof.id
        JOIN ingestion.document AS document ON (document.source, document.id) = (batch.source, coalesce(linked.document_id, batch.document_id))
        ORDER BY page.date DESC, page.id COLLATE "C", (proof.id = page.representative) DESC, proof.id
        """;

    internal sealed record Measure(string Id, string Title, string Number, DateOnly Date, string? Outcome, string? Scope,
        string? TransferTo, DateOnly? EffectiveAt, string? Excerpt, string ReferenceUrl, string Locator, MeasureSource[] Sources);

    internal sealed record MeasureSource(string Id, bool PublicReference, string Document, string DocumentUrl, string DocumentVersion, string License,
        string Locator, string ObservationKey, string[] OtherReferences, string Producer, string Source, DateOnly? PublishedOn,
        DateTime CollectedAt, DateTime? ProviderUpdatedAt, string AssertionKind, string RecordUrl, string? Excerpt,
        string Nature, string ExternalId, string Sha256, string? Scope, string? TransferTo, DateOnly? EffectiveAt,
        long Revision, DateOnly? ObservedOn, string? Role)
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
            _ => Nature == "ethics-opinion" ? "Délibérations et avis" : Document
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
        public string? ProofRole { get; set; }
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
