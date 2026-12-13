using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record BodaccMandateCollection(string Outcome, long? PositionObservationId, DateTimeOffset CollectedAt,
    BiographyOrganizationAttestation? Attestation, bool ExplicitDeparture = false,
    (string First, string Second)? LegacyNoticeDigests = null);

internal sealed class CanonicalBodaccMandates(NpgsqlDataSource dataSource, IHttpClientFactory clients, TimeProvider clock,
    MobilityReadingPilot project, MobilityResponsesClient responses, DocumentResponsesRun reading,
    DocumentAnalysisStore analyses, SnapshotStore snapshots) : IEnrichmentProvider
{
    internal const string Source = "bodacc";
    internal const string CatalogueUrl = "https://www.bodacc.fr/explore/dataset/annonces-commerciales/";
    public string Kind => Source;

    // The overlap is guaranteed even when the HATVP dates only specify a month or year.
    internal const string EligibleMandates = """
        SELECT mandate.position_key AS PositionKey, mandate.position_observation_id AS PositionObservationId,
               mandate.batch_id, mandate.request_hash, person.given_name AS GivenName, person.family_name AS FamilyName,
               organization.display_name AS OrganizationName, title_alias.canonical_title AS Title,
               bounds.from_day AS FromDay, bounds.through_day AS ThroughDay,
               to_char(role.effective_from, CASE role.effective_from_precision
                   WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS DeclaredStart,
               to_char(role.effective_to, CASE role.effective_to_precision
                   WHEN 'year' THEN 'YYYY' WHEN 'month' THEN 'YYYY-MM' ELSE 'YYYY-MM-DD' END) AS DeclaredEnd
        FROM ingestion.current_hatvp_bodacc_position AS mandate
        JOIN ingestion.position_observation AS role ON role.observation_id = mandate.position_observation_id
        JOIN ingestion.bodacc_mandate_title_alias AS title_alias ON title_alias.normalized_title = lower(btrim(role.title))
        JOIN ingestion.person_observation AS person ON person.observation_id = mandate.person_observation_id
        JOIN ingestion.organization_observation AS organization ON organization.observation_id = mandate.organization_observation_id
        JOIN ingestion.declaration_observation AS filing ON filing.observation_id = mandate.declaration_observation_id
        CROSS JOIN LATERAL (
            SELECT CASE filing.filed_precision
                WHEN 'year' THEN filing.filed_value || '-01-01'
                WHEN 'month' THEN filing.filed_value || '-01'
                WHEN 'day' THEN filing.filed_value
                WHEN 'second' THEN left(filing.filed_value, 10)
            END AS filed_day
        ) AS declared
        CROSS JOIN LATERAL (
            SELECT CASE role.effective_from_precision
                WHEN 'year' THEN make_date(extract(year FROM role.effective_from)::integer, 12, 31)
                WHEN 'month' THEN (date_trunc('month', role.effective_from::timestamp) + interval '1 month' - interval '1 day')::date
                ELSE role.effective_from
            END AS from_day,
            CASE WHEN declared.filed_day ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' AND pg_input_is_valid(declared.filed_day, 'date')
                THEN least(role.effective_to, declared.filed_day::date)
            END AS through_day
        ) AS bounds
        WHERE role.effective_from_precision IS NOT NULL AND role.effective_to_precision IS NOT NULL
          AND btrim(person.given_name) <> '' AND btrim(person.family_name) <> '' AND btrim(organization.display_name) <> ''
          AND bounds.from_day > DATE '0001-01-01' AND bounds.from_day < bounds.through_day AND bounds.through_day <= @today
        """;

    private const string EligibleClaim = $"""
        SELECT eligible.PositionObservationId, eligible.GivenName, eligible.FamilyName, eligible.OrganizationName,
               eligible.Title, eligible.FromDay, eligible.ThroughDay, eligible.DeclaredStart, eligible.DeclaredEnd
        FROM ingestion.source AS active
        JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
            (active.key, '', active.revision)
        JOIN ingestion.observation AS observed ON (observed.batch_id, observed.external_id) = (batch.id, @RequestKey)
        CROSS JOIN LATERAL (
            SELECT * FROM ({EligibleMandates}) AS candidate
            WHERE (candidate.PositionObservationId, candidate.batch_id) = (observed.id, observed.batch_id)
            OFFSET 0
        ) AS eligible
        WHERE active.key = 'hatvp';
        """;

    public async Task<EnrichmentResult> ObserveAsync(EnrichmentClaim claim, CancellationToken token)
    {
        var collectedAt = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(collectedAt.UtcDateTime);
        MandateRow? mandate;
        NoticeEdition[] prior;
        bool withdrawn;
        await using (var connection = await dataSource.OpenConnectionAsync(token))
        {
            using var state = await connection.QueryMultipleAsync(new CommandDefinition($"""
                {EligibleClaim}
                SELECT document.external_id AS "Id", document.published_on AS "PublishedOn"
                FROM ingestion.source_scope AS scope
                JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                    (scope.source, scope.scope, scope.revision)
                JOIN ingestion.bodacc_mandate_notice AS notice ON notice.batch_id = batch.id
                JOIN ingestion.document AS document ON document.id = notice.document_id
                WHERE scope.source = 'bodacc' AND scope.scope = @RequestKey AND document.published_on IS NOT NULL;
                SELECT knowledge.document_analysis_withdrawn('bodacc', NULL, @RequestKey, NULL, NULL, NULL, NULL)
                """, new { claim.RequestKey, today },
                commandTimeout: 2, cancellationToken: token));
            mandate = await state.ReadSingleOrDefaultAsync<MandateRow>();
            prior = (await state.ReadAsync<NoticeEdition>()).ToArray();
            withdrawn = await state.ReadSingleAsync<bool>();
        }

        if (withdrawn)
            return new EnrichmentResult("withdrawn");
        if (mandate is null)
            return new EnrichmentResult("ineligible");

        using var client = clients.CreateClient(Source);
        var corrections = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            if (prior.Length > 0)
            {
                await BodaccNotices.NoCorrectionAsync(client, prior.Select(notice => notice.Id).ToArray(),
                    prior.Min(notice => notice.PublishedOn), today, token, reportCorrection: id => corrections.Add(id));
                await RecordCorrectionsAsync(token);
            }

            var input = await BiographyBodaccEvidence.CollectMandateAsync(client, clock, mandate.GivenName, mandate.FamilyName,
                mandate.OrganizationName, mandate.Title, mandate.FromDay, mandate.ThroughDay,
                mandate.DeclaredStart, mandate.DeclaredEnd, token);
            if (input is null || input.Excerpts is { Count: < 2 })
                return claim.ResumeResponse ? RecoveryInputChanged() : await PublishAsync(default, token);
            if (input.Excerpts is not { } excerpts)
                return new EnrichmentResult("transfer-pending", TimeSpan.FromDays(1));

            var candidateIds = excerpts.Select(excerpt => excerpt.Id).ToArray();
            HashSet<string> excluded;
            await using (var connection = await dataSource.OpenConnectionAsync(token))
            {
                excluded = (await connection.QueryAsync<string>(new CommandDefinition("""
                    SELECT external_id FROM ingestion.withdrawal
                    WHERE source = 'bodacc' AND scope = 'document' AND external_id = ANY(@candidateIds)
                    """, new { candidateIds }, cancellationToken: token))).ToHashSet(StringComparer.Ordinal);
            }
            excerpts = excerpts.Where(excerpt => !excluded.Contains(excerpt.Id)).ToArray();
            if (excerpts.Count < 2)
                return claim.ResumeResponse ? RecoveryInputChanged() : await PublishAsync(default, token);

            if (!await BodaccNotices.NoCorrectionAsync(client, excerpts.Select(excerpt => excerpt.Id).ToArray(),
                excerpts.Min(excerpt => excerpt.DatePublication), today, token, reportCorrection: id => corrections.Add(id)))
            {
                excluded.UnionWith(corrections);
                await RecordCorrectionsAsync(token);
            }
            if (excluded.Count > 0)
            {
                excerpts = excerpts.Where(excerpt => !excluded.Contains(excerpt.Id)).ToArray();
                input = input with
                {
                    Notices = input.Notices.Where(notice => !excluded.Contains(notice.Id)).ToArray(),
                    Excerpts = excerpts
                };
            }
            if (excerpts.Count < 2)
                return claim.ResumeResponse ? RecoveryInputChanged() : await PublishAsync(default, token);

            var request = BodaccAdministrationReading.Prepare(responses, excerpts);
            if (request is null)
                return new EnrichmentResult("input-too-large");
            var version = BodaccAdministrationReading.Contract;
            var fingerprint = request.ComputeSha256();
            var reuseKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{version}:{fingerprint}")));
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                FormattableString.Invariant($"{mandate.PositionObservationId}:{reuseKey}"))));
            var inputDocumentId = await analyses.CaptureBodaccInputAsync(claim.RequestKey, mandate.PositionObservationId,
                sha256, version, collectedAt, token);
            var binding = new DocumentAnalysisInput(reuseKey, MobilityResponsesClient.Model, version, "1", "1",
                null, default, CatalogueUrl, sha256, version,
                MaySubmit: project.Region is "Europe" or "Global" && project.ProjectId?.StartsWith("proj_", StringComparison.Ordinal) == true
                    && !string.IsNullOrEmpty(project.ApiKey),
                InputDocumentId: inputDocumentId, DocumentAliases: excerpts.Select(excerpt => excerpt.Id).ToArray());
            var result = await reading.ReadAsync(claim, binding, (_, _, _) => Task.FromResult<OpenAiRequest?>(request),
                async (attempt, response, cancellationToken) =>
                {
                    IReadOnlyDictionary<string, BodaccAdministrationFact[]> facts;
                    try
                    {
                        facts = BodaccAdministrationReading.Read(response, excerpts);
                    }
                    catch (Exception error) when (error is JsonException or InvalidDataException)
                    {
                        return new EnrichmentResult("analysis-invalid-response");
                    }

                    var assessment = await BiographyBodaccEvidence.ConfirmMandateAsync(client, clock, input, facts,
                        cancellationToken, id => corrections.Add(id));
                    await RecordCorrectionsAsync(cancellationToken);
                    return await PublishAsync(assessment, cancellationToken,
                        new BodaccAnalysisAdmission(attempt.Id, binding, response));
                }, token);
            return result.Outcome == MobilityReadingPilotRun.RecoveryInputChanged ? RecoveryInputChanged() : result;
        }
        catch (BodaccHistoryIncompleteException)
        {
            await RecordCorrectionsAsync(token);
            return new EnrichmentResult("history-incomplete", Retryable: true);
        }

        async Task RecordCorrectionsAsync(CancellationToken cancellationToken)
        {
            if (corrections.Count > 0)
            {
                await snapshots.RecordBodaccCorrectionsAsync(corrections.ToArray(), cancellationToken);
                corrections.Clear();
            }
        }

        async Task<EnrichmentResult> PublishAsync(BodaccMandateAssessment assessment,
            CancellationToken cancellationToken, BodaccAnalysisAdmission? analysis = null)
        {
            var (attestation, departure, legacyNoticeDigests) = assessment;
            var outcome = attestation is null ? "no-result" : "confirmed";
            var result = new BodaccMandateCollection(outcome, mandate.PositionObservationId, collectedAt, attestation, departure,
                legacyNoticeDigests);
            var stored = await snapshots.AcceptBodaccMandateAsync(claim, result, cancellationToken, analysis);
            return stored.Outcome switch
            {
                "superseded" => new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1)),
                "preserved-current-edition" => new EnrichmentResult(stored.Outcome, TimeSpan.FromDays(30)),
                "accepted" or "unchanged" => new EnrichmentResult(outcome, TimeSpan.FromDays(attestation is null ? 90 : 30)),
                _ => new EnrichmentResult(stored.Outcome)
            };
        }
    }

    private static EnrichmentResult RecoveryInputChanged() =>
        new(MobilityReadingPilotRun.RecoveryInputChanged, TimeSpan.FromMinutes(1));

    private sealed record NoticeEdition(string Id, DateOnly PublishedOn);
    private sealed record MandateRow(long PositionObservationId, string GivenName, string FamilyName, string OrganizationName,
        string Title, DateOnly FromDay, DateOnly ThroughDay, string DeclaredStart, string DeclaredEnd);
}
