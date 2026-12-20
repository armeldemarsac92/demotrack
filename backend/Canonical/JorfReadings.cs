using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

// Historical decisions can come from the answer itself. They identify the
// original record. Only the cited lines can attest an additional role.
internal sealed partial record JorfReading(Guid Binding, JorfAct Act, JorfFact Fact, JsonElement? Issuer, Guid? Review = null, string? Assignment = null)
{
    private sealed record Answer(Guid Attempt, Guid Binding, string Digest, string Capture, string Model,
        string Request, string Response, string Proofs);
    private sealed record Article(string TextId, string ArticleId, string Path, string Title, string Kind,
        string[] Segments, DateTime EditionOrder, string PublishedOn, string ArchiveSha256, string ArchiveVersion, string[] Aliases);
    private sealed record Witness(string Key, string Kind, string Name, string Excerpt, string Locator,
        string? Context, string? ContextLocator, string? EffectiveOn, string? SignedOn, string? Nor,
        string? GovernmentRole, JsonElement? Issuer);
    private sealed record Measure(string Article, string Kind, string Name, string? EffectiveAt,
        int Segment, int? ScopeSegment, int? ScopeEndSegment, string? Role = null, bool? Conditional = null);

    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<Dictionary<string, JorfReading>> ReadAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        JorfSnapshot snapshot, DateTime edition, string[]? wanted, CancellationToken token)
    {
        var document = snapshot.Document;
        var rows = await db.QueryAsync<Answer>(new CommandDefinition("""
            WITH restricted AS MATERIALIZED (
                SELECT id FROM ingestion.document_reading_restriction WHERE source = 'jorf'
                UNION ALL SELECT id FROM ingestion.legacy_reading_restriction WHERE source = 'jorf'
            )
            SELECT a.id AS Attempt, b.binding_id AS Binding, d.sha256 AS Digest, d.analysis_input::text AS Capture,
                   a.model, a.request_json AS Request, a.response_json AS Response, checked.proofs::text AS Proofs
            FROM knowledge.document_analysis_binding b
            JOIN knowledge.enrichment_request q ON (q.kind, q.request_key, q.input_revision, q.documentary_generation) =
                (b.kind, b.request_key, b.input_revision, b.documentary_generation)
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN ingestion.document d ON d.id = b.input_document_id AND d.source = b.kind
            CROSS JOIN LATERAL (
                SELECT jsonb_agg(jsonb_build_object(
                    'Key', o.external_id, 'Kind', n.decision_kind, 'Name', btrim(concat_ws(' ', person.given_name, person.family_name)),
                    'Excerpt', n.excerpt, 'Locator', o.locator, 'Context', n.context_excerpt, 'ContextLocator', n.context_locator,
                    'EffectiveOn', n.effective_on, 'SignedOn', n.signed_on, 'Nor', n.nor,
                    'GovernmentRole', n.government_role, 'Issuer', n.cabinet_issuer) ORDER BY edition.revision DESC) AS proofs
                FROM ingestion.nominal_decision_observation n
                JOIN ingestion.batch edition ON edition.id = n.batch_id AND edition.source = d.source
                JOIN ingestion.document doc ON doc.id = edition.document_id
                JOIN LATERAL (SELECT id, locator, external_id FROM ingestion.public_observation
                              WHERE id = n.observation_id LIMIT 1) o ON true
                JOIN ingestion.person_observation person ON (person.batch_id, person.source_entity_id) = (n.batch_id, n.person_key)
                JOIN LATERAL (SELECT FROM ingestion.public_observation
                              WHERE id = person.observation_id LIMIT 1) holder ON true
                WHERE n.article_id = d.analysis_input ->> 'ArticleId' AND n.text_id = d.analysis_input ->> 'TextId'
                  AND n.title = d.title AND n.published_on::text = d.analysis_input ->> 'PublishedOn'
                  AND (doc.external_id, doc.sha256, doc.url, doc.license, doc.producer, edition.edition_order) =
                      (@ExternalId, @Sha256, @Url, @License, @Producer, @edition)
                  AND split_part(doc.version, ':articles:', 1) = d.analysis_input ->> 'ArchiveVersion'
                  AND n.analysis_binding_id IS NULL
            ) checked
            WHERE b.kind = 'jorf' AND b.document_version = 'measure-article:1' AND b.withdrawn_at IS NULL
              AND q.outcome = 'analysis-ready' AND q.documentary_input = decode(d.sha256, 'hex')
              AND a.schema_version = '1' AND (d.analysis_input ->> 'Kind', a.contract_version, a.prompt_version) IN (
                  ('delegation_signature', 'jorf-measure-v1', '3'), ('maintien_detachement', 'jorf-measure-v1', '5'),
                  ('prime_minister_cabinet', 'jorf-institutional-v1', '3'), ('government', 'jorf-institutional-v1', '4'))
              AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
              AND a.request_sha256 = encode(sha256(convert_to(a.request_json, 'UTF8')), 'hex')
              AND (d.id, d.external_id, d.sha256, d.version) = (b.input_revision, b.request_key, b.document_sha256, 'analysis-input:' || b.document_version)
              AND d.analysis_input ->> 'ArchiveSha256' = @Sha256 AND d.title = d.analysis_input ->> 'Title'
              AND d.analysis_input ->> 'EditionOrder' = @orderText
              AND d.url = 'https://www.legifrance.gouv.fr/jorf/article_jo/' || (d.analysis_input ->> 'ArticleId')
              AND (d.license, d.producer) = (@License, @Producer)
              AND (d.analysis_input ->> 'ArticleId' = ANY(@wanted::text[]) OR @wanted::text[] IS NULL)
              AND d.external_id = (d.analysis_input ->> 'ArticleId') || ':' || @Sha256 || ':' || (d.analysis_input ->> 'ArchiveVersion')
              AND b.document_aliases = ARRAY(SELECT jsonb_array_elements_text(d.analysis_input -> 'Aliases'))
              AND NOT knowledge.document_analysis_withdrawn(b.kind, NULL, b.request_key, b.document_version,
                  b.document_sha256, b.attempt_id, b.document_aliases)
              AND NOT EXISTS (SELECT FROM restricted r WHERE r.id = d.id)
              AND checked.proofs IS NOT NULL
            ORDER BY b.request_key
            FOR SHARE OF b, q, d, a SKIP LOCKED
            """, new
        {
            document.ExternalId,
            document.Url,
            document.License,
            document.Producer,
            document.Sha256,
            edition,
            orderText = edition.ToString("s", CultureInfo.InvariantCulture),
            wanted
        }, tx, cancellationToken: token));

        var readings = new Dictionary<string, JorfReading>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var response = ArchivedDocumentAnalysis.Read(row.Attempt, row.Model, row.Request, row.Response, singleItemArray: true);
            if (response is null || !response.Result.TryGetProperty("facts", out var facts) || facts.ValueKind != JsonValueKind.Array)
                continue;

            Article? article;
            try { article = JsonSerializer.Deserialize<Article>(row.Capture); }
            catch (JsonException) { continue; }
            if (article?.Segments is not { Length: > 0 } lines || lines.Any(string.IsNullOrWhiteSpace) ||
                !DateOnly.TryParseExact(article.PublishedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
                snapshot.Stock is { } window && (day < window.Start || day > window.End) ||
                Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(article))) != row.Digest ||
                !JsonElement.DeepEquals(response.Input, JsonSerializer.SerializeToElement(new
                {
                    article = article.ArticleId,
                    title = article.Title,
                    segments = lines.Select((line, i) => (line, i)).ToDictionary(t => t.i + 1, t => t.line)
                })))
                continue;

            var witnesses = JsonSerializer.Deserialize<Witness[]>(row.Proofs)!;
            foreach (var item in facts.EnumerateArray())
            {
                Measure? candidate;
                try { candidate = item.Deserialize<Measure>(Wire); }
                catch (JsonException) { continue; }
                if (candidate is null || candidate.Article != article.ArticleId || string.IsNullOrWhiteSpace(candidate.Name) ||
                    candidate.Conditional == true || candidate.Segment < 1 || candidate.Segment > lines.Length ||
                    (article.Kind is "government" or "prime_minister_cabinet"
                        ? candidate.Kind is not ("nomination" or "fin_fonctions") || candidate.Conditional is not null
                        : candidate.Kind != article.Kind || candidate.Conditional is not false || candidate.Role is not null))
                    continue;

                var start = candidate.ScopeSegment ?? candidate.Segment;
                var end = candidate.ScopeEndSegment ?? start;
                if (start < 1 || end < start || end > lines.Length ||
                    candidate.ScopeSegment is null && (candidate.ScopeEndSegment is not null || candidate.Kind == "delegation_signature"))
                    continue;

                var excerpt = JorfConnector.CabinetLine(lines[candidate.Segment - 1]);
                var context = start == candidate.Segment && end == start ? null :
                    string.Join('\n', lines[(start - 1)..end].Select(JorfConnector.CabinetLine));
                var name = candidate.Name.Replace("\u200B", "", StringComparison.Ordinal).Trim();
                var position = excerpt.IndexOf(name, StringComparison.OrdinalIgnoreCase);
                if (position < 0 || name.Length == 0 || position > 0 && char.IsLetterOrDigit(excerpt[position - 1]) ||
                    position + name.Length < excerpt.Length && char.IsLetterOrDigit(excerpt[position + name.Length]))
                    continue;

                var locator = JorfConnector.ArticleLocator(article.Path, article.ArticleId, candidate.Segment - 1);
                var scope = context is null ? null : JorfConnector.ArticleLocator(article.Path, article.ArticleId, start - 1, end - 1);
                var proof = witnesses.FirstOrDefault(w => w.Kind == candidate.Kind && w.Excerpt == excerpt && w.Context == context &&
                    w.Locator == locator && w.ContextLocator == scope && w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (proof is null || !proof.Key.StartsWith("jorf:decision:jorf:fact:", StringComparison.Ordinal))
                    continue;

                var tail = excerpt[(position + name.Length)..];
                var suffix = tail.Trim(' ', ',', '.', ':');
                var role = tail.Length > 0 && tail[0] is (' ' or ',' or ':') && !string.IsNullOrWhiteSpace(candidate.Role) &&
                    suffix.Equals(candidate.Role, StringComparison.OrdinalIgnoreCase) ? suffix : null;
                var fact = new JorfFact(proof.Key["jorf:decision:".Length..], proof.Kind, proof.Name, proof.EffectiveOn,
                    article.ArticleId, proof.Locator, excerpt, proof.ContextLocator, context, proof.GovernmentRole, role);
                var act = new JorfAct("jorf:act:" + article.TextId, article.TextId, proof.Nor, article.Title, "",
                    "https://www.legifrance.gouv.fr/jorf/id/" + article.TextId, article.PublishedOn, proof.SignedOn, null, null, [fact])
                { GovernmentAppointment = article.Kind == "government" };
                if (!readings.TryGetValue(fact.Id, out var previous) || previous.Fact.ExtractedRoleTitle is null && role is not null)
                    readings[fact.Id] = new(row.Binding, act, fact, proof.Issuer);
            }
        }
        return readings;
    }
}
