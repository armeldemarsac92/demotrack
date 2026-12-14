using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;
using static Demotrack.Canonical.Ingestion.ArchivedDocumentAnalysis;

namespace Demotrack.Canonical;

internal sealed record ArchivedSenateAnalysis(Guid AttemptId, string ExecutionOrigin, DateOnly DepositedOn,
    IReadOnlyList<SenateHearingReading> Affiliations, int PendingDates);

internal sealed record SenateHearingReading(string Person, string Organization, string Role, DateOnly? HearingOn,
    int? DateParagraph, int RoleParagraph, int? OrganizationParagraph)
{
    public override string ToString() => nameof(SenateHearingReading);
}

internal sealed class SenateHearingAnalysisEnrichment(NpgsqlDataSource dataSource)
{
    public const string Kind = "senat-hearings";

    public async Task<ArchivedSenateAnalysis?> ReadArchivedAsync(EnrichmentClaim claim, string approvedSha256,
        CancellationToken token)
    {
        if (claim.Kind != Kind || !Guid.TryParse(claim.Continuation, out var attemptId))
            return null;

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT key FROM ingestion.source WHERE key = @Kind FOR SHARE", new { Kind }, transaction, cancellationToken: token));
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return null;

        var archive = await connection.QuerySingleOrDefaultAsync<Archive>(new CommandDefinition("""
            SELECT document.producer, document.title, document.url, document.license,
                   right(binding.document_version, 10) AS "Deposit", request.senate_analysis_capture->>'ExecutionOrigin' AS "Origin",
                   attempt.schema_version AS "Schema", attempt.model, attempt.request_json AS "Request", attempt.response_json AS "Response"
            FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            JOIN knowledge.enrichment_request AS request ON (request.kind, request.request_key) = (binding.kind, binding.request_key)
            JOIN ingestion.document AS document ON (document.source, document.id) = (binding.kind, binding.input_document_id)
            CROSS JOIN LATERAL (SELECT format('https://www.senat.fr/rap/%1$s/%1$s.html',
                split_part(document.url, '/', 5)) AS cover) AS report
            LEFT JOIN ingestion.source_scope AS current ON (current.source, current.scope) = (binding.kind, binding.request_key)
            WHERE (binding.attempt_id, binding.kind, binding.request_key, binding.input_revision,
                   binding.documentary_generation, binding.document_sha256) =
                  (@attemptId, @Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @approvedSha256)
              AND binding.withdrawn_at IS NULL AND attempt.payload_redacted_at IS NULL
              AND attempt.status = 'response_received' AND attempt.contract_version = 'senate-hearing-affiliations-v3'
              AND (attempt.prompt_version, attempt.schema_version) IN (('1','1'), ('2','1'), ('3','2'), ('4','2'))
              AND attempt.request_sha256 = encode(sha256(convert_to(attempt.request_json, 'UTF8')), 'hex')
              AND attempt.reuse_key = encode(request.documentary_input, 'hex')
              AND document.id = binding.input_revision AND document.external_id = binding.request_key
              AND document.sha256 = binding.document_sha256 AND document.version = 'analysis-input:' || binding.document_version
              AND binding.document_version = attempt.contract_version || ':' || right(binding.document_version, 10)
              AND document.producer = 'Sénat' AND document.license <> ''
              AND document.url ~ '^https://www\.senat\.fr/rap/([alr][0-9]{2}-[0-9]{1,4}(-[0-9]{1,4}){0,4})/\1[1-9][0-9]{0,3}\.html$'
              AND binding.request_key = split_part(document.url, '/', 5) || ':hearings'
              AND binding.document_aliases @> ARRAY[document.url, report.cover]
              AND request.senate_analysis_capture->>'ExecutionOrigin' IN ('manual_import', 'scheduled_collection')
              AND CASE request.senate_analysis_capture->>'Mode'
                  WHEN 'manual' THEN request.senate_analysis_capture->>'Selector' = substr(document.url, length('https://www.senat.fr') + 1)
                  WHEN 'catalogue' THEN request.senate_analysis_capture->>'Selector' = report.cover
                  ELSE false END
              AND ((current.scope IS NULL AND binding.admitted_batch_id IS NULL) OR EXISTS (
                  SELECT FROM ingestion.batch AS admitted JOIN ingestion.document AS active ON active.id = admitted.document_id
                  WHERE (admitted.source, admitted.publication_scope, admitted.revision) =
                        (current.source, current.scope, current.revision)
                    AND admitted.id = binding.admitted_batch_id AND active.sha256 = document.sha256 AND active.url = document.url
                    AND active.version = binding.document_version || ':capture:' || admitted.revision
              ))
              AND NOT knowledge.document_analysis_withdrawn(binding.kind, binding.catalogue_observation_id, binding.request_key,
                  binding.document_version, binding.document_sha256, attempt.id, binding.document_aliases)
            FOR SHARE OF binding, attempt
            """, new { attemptId, Kind, claim.RequestKey, claim.InputRevision, claim.DocumentaryGeneration, approvedSha256 },
            transaction, cancellationToken: token));

        if (archive is null || !DateOnly.TryParseExact(archive.Deposit, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var depositedOn) ||
            Read(attemptId, archive.Model, archive.Request, archive.Response) is not { } analysis ||
            !analysis.Input.TryGetProperty("source", out var source) || !HasValue(source, "Producer", archive.Producer) ||
            !HasValue(source, "Title", archive.Title) || !HasValue(source, "Url", archive.Url) ||
            !HasValue(source, "License", archive.License) || !HasValue(source, "DepositedOn", archive.Deposit) ||
            !analysis.Input.TryGetProperty("paragraphs", out var paragraphs) || paragraphs.ValueKind != JsonValueKind.Array ||
            !analysis.Result.TryGetProperty("affiliations", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return null;

        try
        {
            var passages = new Dictionary<int, string>();
            foreach (var paragraph in paragraphs.EnumerateArray())
            {
                if (paragraph.Deserialize<Passage>() is not { Number: > 0, Text.Length: > 0 } passage ||
                    !passages.TryAdd(passage.Number, Normalize(passage.Text)))
                    return null;
            }

            var readings = new List<SenateHearingReading>();
            var pendingDates = 0;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.Deserialize<Affiliation>() is not
                    {
                        Person.Length: > 0, Role.Length: > 0,
                        Paragraphs.Length: 2 or 3
                    } affiliation || affiliation.Paragraphs[1] is not { } role)
                    return null;
                if (archive.Schema == "2" && affiliation is { Organization: null, Paragraphs.Length: 2 })
                    continue;

                var date = affiliation.Paragraphs[0];
                var context = affiliation.Paragraphs.Length == 3 ? affiliation.Paragraphs[2] : null;
                if (affiliation.HearingOn.HasValue != date.HasValue || affiliation.HearingOn == default(DateOnly) ||
                    (date is null && archive.Schema != "2") ||
                    (date is { } day && (!passages.ContainsKey(day) || day >= role)) ||
                    (affiliation.Paragraphs.Length == 3 && context is null) || context < date || context > role ||
                    !passages.TryGetValue(role, out var evidence) || !Supports(evidence, affiliation.Person) ||
                    !Supports(evidence, affiliation.Role) || !passages.TryGetValue(context ?? role, out var organization) ||
                    (affiliation.Organization is { } label ? !Supports(organization, label)
                        : context is null || context <= date || context >= role || organization.Length == 0))
                    return null;

                if (date is { } paragraph && ParseHearingDate(passages[paragraph], depositedOn) != affiliation.HearingOn)
                {
                    pendingDates++;
                    continue;
                }

                readings.Add(new(affiliation.Person, affiliation.Organization ?? organization, affiliation.Role,
                    affiliation.HearingOn, date, role, context));
            }
            return readings.Count == 0 && pendingDates == 0
                ? null
                : new(attemptId, archive.Origin, depositedOn, readings, pendingDates);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static DateOnly? ParseHearingDate(string heading, DateOnly depositedOn)
    {
        const string prefix = "Séance du ";
        if (heading.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            heading = heading[prefix.Length..];

        // Some headings name the delegation after the date. A second possible date is ambiguous.
        var separator = heading.IndexOf(" - ", StringComparison.Ordinal);
        if (separator >= 0)
        {
            if (heading.AsSpan(separator).ContainsAnyInRange('0', '9'))
                return null;
            heading = heading[..separator];
        }

        var normalized = Regex.Replace(heading, @"\b1er ", "1 ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return DateOnly.TryParseExact(normalized, ["dddd d MMMM yyyy", "d MMMM yyyy"],
            CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out var date) && date <= depositedOn ? date : null;
    }

    private static string Normalize(string value) => Regex.Replace(value, @"\s+", " ").Trim().Normalize();
    private static bool Supports(string passage, string value) =>
        !string.IsNullOrWhiteSpace(value) && passage.Contains(Normalize(value), StringComparison.Ordinal);

    private sealed record Archive(string Producer, string Title, string Url, string License, string Deposit, string Origin,
        string Schema, string Model, string Request, string Response)
    {
        public override string ToString() => nameof(Archive);
    }

    private sealed record Passage([property: JsonPropertyName("paragraph")] int Number,
        [property: JsonPropertyName("text")] string Text);
    private sealed record Affiliation([property: JsonPropertyName("person")] string Person,
        [property: JsonPropertyName("organization"), JsonRequired] string? Organization,
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("hearing_on"), JsonRequired] DateOnly? HearingOn,
        [property: JsonPropertyName("paragraphs")] int?[] Paragraphs);
}
