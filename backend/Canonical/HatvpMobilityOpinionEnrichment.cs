using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using static Demotrack.Canonical.Ingestion.ArchivedDocumentAnalysis;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class HatvpMobilityOpinionEnrichment(NpgsqlDataSource dataSource)
{
    public const string Kind = "hatvp-mobility-opinions";
    internal const string LunaContract = "hatvp-mobility-observations-v5-excerpt-p12-fields-luna";

    internal sealed record Capture(ArchivedDocumentAnalysis Analysis, string Url, string Producer, string License,
        string Number, string Version, Guid? Admitted, long? CurrentRevision, string Sha256,
        string Contract, string ReuseKey, Guid BindingId)
    {
        public override string ToString() => nameof(Capture);
    }

    public async Task<SnapshotResult?> QualifyAsync(string requestKey, MobilityApproval approval, CancellationToken token)
    {
        var claim = await new EnrichmentQueue(dataSource).ClaimAsync(Kind, token, requestKey);
        if (claim is null)
            return await FindAdmissionAsync(requestKey, approval, token);

        var capture = await ReadArchivedAsync(claim, approval.DocumentSha256, token);
        if (capture is null)
            return null;
        if (capture.Admitted is not null)
            return await FindAdmissionAsync(requestKey, approval, token);

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var pdf = await HatvpMobilityOpinionConnector.CollectAsync(client, new Uri(capture.Url), token);
        return await AcceptAsync(claim, approval, capture, pdf, token);
    }

    internal Task<SnapshotResult?> AcceptAsync(EnrichmentClaim claim, MobilityApproval approval, Capture capture,
        byte[] pdf, CancellationToken token, Func<bool>? permitted = null) =>
        AcceptCoreAsync(claim, approval, capture, pdf, token, permitted);

    internal Task<SnapshotResult?> AcceptAttestedAsync(EnrichmentClaim claim, Capture capture, byte[] pdf,
        MobilityAttestationPermission permission, string firstKey, CancellationToken token, Func<bool> permitted) =>
        AcceptCoreAsync(claim, null, capture, pdf, token, permitted, permission, firstKey);

    private async Task<SnapshotResult?> AcceptCoreAsync(EnrichmentClaim claim, MobilityApproval? approval, Capture capture,
        byte[] pdf, CancellationToken token, Func<bool>? permitted, MobilityAttestationPermission? permission = null,
        string? firstKey = null)
    {
        var key = $"{Kind}:{claim.RequestKey}";
        var replacements = new HashSet<string>();
        var sha = approval?.DocumentSha256 ?? capture.Sha256;
        if (permitted?.Invoke() is false || !HatvpMobilityOpinionConnector.Matches(pdf, sha, capture.Analysis.Input))
            return null;
        // The existing manual oracle cannot admit one half of an autonomous pair.
        if (permission is null && (capture.Contract is MobilityReadingInstructions.FirstContract or MobilityReadingInstructions.AttestationContract))
            return null;
        var observations = approval is null ? null : MobilityAdmission.Read(capture.Analysis, key, approval, replacements);

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // No database lock is held during acquisition or PDF decoding.
        var current = await ReadLockedAsync(connection, transaction, claim, sha, token);
        if (permitted?.Invoke() is false || current is null || current.Admitted is not null || current.Url != capture.Url ||
            current.CurrentRevision != capture.CurrentRevision || current.Contract != capture.Contract ||
            current.Analysis.AttemptId != capture.Analysis.AttemptId ||
            current.Analysis.Input.GetRawText() != capture.Analysis.Input.GetRawText() ||
            current.Analysis.Result.GetRawText() != capture.Analysis.Result.GetRawText())
            return null;

        Guid? firstBinding = null;
        if (permission is not null && firstKey is not null && current.Contract == MobilityReadingInstructions.AttestationContract)
        {
            var first = await ReadLockedAsync(connection, transaction, claim, sha, token, firstKey);
            if (first is not { Contract: MobilityReadingInstructions.FirstContract } ||
                MobilityAdmission.Attest(current.Analysis, first.Analysis, key, sha, permission) is not { } attested)
                return null;
            firstBinding = first.BindingId;
            approval = attested.Approval;
            observations = attested.Observations;
        }
        if (observations is null || approval is null)
            return null;

        // Preserve the citations of this reading before retention combines the exercises.
        var readEvidence = observations.ToDictionary(o => o.Evidence.ExternalId, o => o.Evidence);
        var verified = observations.OfType<PositionObservation>().Where(p => p.Evidence.IsPublic)
            .ToDictionary(p => p.Evidence.ExternalId);
        if (current.CurrentRevision is { } revision)
        {
            var previous = await connection.QueryAsync<StoredPosition>(new CommandDefinition("""
                SELECT d.sha256, d.producer, d.license, o.external_id AS "Key", o.source_record_id AS "Anchor", o.locator, o.visibility = 'public' AS "Visible",
                       p.title, p.position_kind AS "Kind", p.position_type_label AS "ProposedType",
                       coalesce(p.position_type_label, type.label, replace(p.position_kind, '_', ' ')) AS "TypeLabel",
                       p.temporal_status AS "Status", p.effective_from::timestamp AS "Start",
                       p.effective_to::timestamp AS "End", p.mandate_basis IS NOT NULL AS "Mandate",
                       p.effective_from_precision AS "StartPrecision", p.effective_to_precision AS "EndPrecision",
                       to_json(o.document_references)::text AS "ReferencesJson",
                       p.organization_key AS "OrganizationKey", org.display_name AS "Organization", company.locator AS "OrganizationLocator",
                       person.given_name AS "Given", person.family_name AS "Family", holder.locator AS "HolderLocator",
                       EXISTS (SELECT FROM knowledge.position_proof pp WHERE pp.observation_id = o.id AND pp.appointment_id IS NOT NULL)
                           OR cardinality(o.document_references) > 0 AS "HasAppointment",
                       EXISTS (SELECT FROM knowledge.position_proof pp WHERE pp.observation_id = o.id AND cardinality(pp.holder_references) > 0)
                           OR cardinality(holder.document_references) > 0 AS "HasPriorOpinion",
                       (SELECT json_agg(locator)::text
                        FROM knowledge.position_proof proof
                        CROSS JOIN LATERAL (VALUES (proof.position_locator), (proof.holder_locator),
                                                   (proof.organization_locator)) AS citations(locator)
                        WHERE proof.observation_id = o.id) AS "ProofLocatorsJson"
                FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                JOIN ingestion.position_observation p ON p.batch_id = b.id
                LEFT JOIN ingestion.position_type type ON type.code = p.position_kind
                JOIN ingestion.observation o ON o.id = p.observation_id
                JOIN ingestion.organization_observation org ON org.batch_id = b.id AND org.source_entity_id = p.organization_key
                JOIN ingestion.observation company ON company.id = org.observation_id
                JOIN ingestion.person_observation person ON person.batch_id = b.id AND person.source_entity_id = p.person_key
                JOIN ingestion.observation holder ON holder.id = person.observation_id
                WHERE (b.source, b.publication_scope, b.revision) = (@Kind, @RequestKey, @revision)
                  AND (o.visibility = 'public' OR p.temporal_status = 'planned')
                """, new { Kind, claim.RequestKey, revision }, transaction, cancellationToken: token));
            if (permission is not null && previous.Any(old => old.Visible &&
                    (old.Start is not null && !permission.Allows("start") || old.End is not null && !permission.Allows("end") ||
                        old.HasAppointment && !permission.Allows("appointment") || old.HasPriorOpinion && !permission.Allows("prior_opinions"))))
                return null;
            if (await RetainAsync(connection, transaction, permission is null ? previous : previous.Where(old => old.Visible),
                    observations, approval, current, replacements, verified, token) is not { } combined)
                return null;
            observations = combined;
        }

        if (replacements.Count != 0)
            return null;

        var document = new ObservationDocument(key, current.Version, current.Producer, $"Avis de mobilité HATVP n° {current.Number}",
            current.Url, current.License, DateTimeOffset.UtcNow, null, approval.DocumentSha256);
        var snapshot = new ObservationSnapshot(Kind, document, observations, observations.Count, 0,
            new Dictionary<string, int>());
        var result = await SnapshotStore.AcceptAsync(connection, transaction, snapshot, claim.RequestKey,
            current.CurrentRevision, token);
        if (result.Outcome != "accepted" || result.BatchId is null)
            return null;

        var bound = await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            -- Withdrawal follows the whole opinion. Old office and composite keys
            -- are evidence restrictions, never a reason to merge two identities.
            WITH prior AS (
                SELECT observed.kind, keys.external_id
                FROM ingestion.batch AS batch
                JOIN ingestion.observation AS observed ON observed.batch_id = batch.id
                CROSS JOIN LATERAL (
                    VALUES (observed.external_id), (observed.source_record_id)
                    UNION ALL
                    SELECT alias.external_id FROM ingestion.observation_withdrawal_key AS alias
                    WHERE alias.observation_id = observed.id AND alias.scope = 'observation'
                ) AS keys(external_id)
                WHERE (batch.source, batch.publication_scope) = (@Kind, @RequestKey)
                  AND batch.id <> @BatchId
            )
            INSERT INTO ingestion.observation_withdrawal_key (observation_id, scope, external_id)
            SELECT observed.id, alias.scope, alias.external_id
            FROM ingestion.observation AS observed
            CROSS JOIN LATERAL (
                VALUES ('document', @Url), ('document', @DocumentKey), ('document', @RequestKey),
                       ('observation', @RequestKey), ('observation', @DocumentKey || ':subject')
                UNION ALL
                SELECT 'observation', prior.external_id FROM prior WHERE prior.kind = observed.kind
            ) AS alias(scope, external_id)
            WHERE observed.batch_id = @BatchId AND alias.external_id <> observed.external_id
            ON CONFLICT DO NOTHING;

            WITH linked AS MATERIALIZED (
                SELECT knowledge.link_position_proofs(@BatchId, @CurrentRevision, @verified::jsonb)
            ), admitted AS (
                UPDATE knowledge.document_analysis_binding
                SET admitted_batch_id = @BatchId, admitted_at = transaction_timestamp(), mobility_release = @release,
                    mobility_attestation_binding_id = @firstBinding
                FROM linked
                WHERE (attempt_id, kind, request_key, input_revision, documentary_generation, document_sha256) =
                      (@AttemptId, @Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @DocumentSha256)
                  AND withdrawn_at IS NULL AND admitted_batch_id IS NULL
                  AND NOT knowledge.hatvp_analysis_withdrawn(catalogue_observation_id, request_key,
                      document_version, document_sha256, attempt_id)
                RETURNING attempt_id
            )
            UPDATE knowledge.enrichment_request
            SET outcome = 'documented', next_attempt_at = CASE WHEN @release THEN transaction_timestamp() + interval '1 day' END,
                continuation = NULL,
                lease_token = NULL, lease_expires_at = NULL
            WHERE (kind, request_key, lease_token) = (@Kind, @RequestKey, @LeaseToken)
              AND lease_expires_at > clock_timestamp() AND continuation = (SELECT attempt_id::text FROM admitted)
            RETURNING true
            """, new
        {
            result.BatchId,
            current.Url,
            current.CurrentRevision,
            verified = JsonSerializer.Serialize(verified.Select(p => new
            {
                id = p.Key,
                starts = p.Value.EffectiveFrom,
                ends = p.Value.EffectiveTo,
                mandate = p.Value.Mandate is not null,
                starts_precision = p.Value.EffectiveFromPrecision,
                ends_precision = p.Value.EffectiveToPrecision,
                position_locator = p.Value.Evidence.Locator,
                position_references = p.Value.Evidence.References,
                appointment_id = p.Value.Evidence.References.Select(OfficialActReference.Read).SingleOrDefault(),
                holder_locator = readEvidence[p.Value.PersonKey].Locator,
                holder_references = readEvidence[p.Value.PersonKey].References,
                organization_locator = readEvidence[p.Value.OrganizationKey!].Locator,
                organization_references = readEvidence[p.Value.OrganizationKey!].References
            })),
            DocumentKey = key,
            current.Analysis.AttemptId,
            Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            approval.DocumentSha256,
            claim.LeaseToken,
            firstBinding,
            release = permitted is not null
        }, transaction, cancellationToken: token));
        if (!bound)
            return null;

        // This adapter only places independently cited opinions on a person.
        // The surviving holder proofs can include references omitted by this reading.
        if (current.CurrentRevision is not null)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE ingestion.named_act a SET cited_acts = o.document_references
                FROM ingestion.observation o
                WHERE o.batch_id = @BatchId AND a.observation_id = o.id
                  AND a.cited_acts IS DISTINCT FROM o.document_references
                """, new { result.BatchId }, transaction, cancellationToken: token));

        // The current reading can omit a citation still attested on these same bytes.
        var appointments = (await connection.QueryAsync<(string Id, string[] References)>(new CommandDefinition("""
            SELECT o.external_id, o.document_references
            FROM ingestion.observation o JOIN ingestion.position_observation p ON p.observation_id = o.id
            WHERE o.batch_id = @BatchId AND o.visibility = 'public' AND cardinality(o.document_references) > 0
              AND p.position_kind = 'administrative_assignment' AND p.temporal_status = 'observed_current'
            """, new { result.BatchId }, transaction, cancellationToken: token))).ToDictionary(a => a.Id, a => a.References);
        if (appointments.Count > 0)
        {
            var rows = observations.Select(o => o is PositionObservation position
                ? position with { Evidence = position.Evidence with { References = appointments.GetValueOrDefault(o.Evidence.ExternalId, []) } }
                : o);
            await SnapshotStore.SaveAssignmentsAsync(connection, transaction, result.BatchId.Value,
                OfficialAppointments.Directory(rows), token);
        }
        if (permitted?.Invoke() is false)
            return null;

        await transaction.CommitAsync(token);
        return result;
    }

    private sealed record StoredPosition(string Sha256, string Producer, string License, string Key, string Anchor,
        string Locator, bool Visible, string Title, string Kind, string? ProposedType, string TypeLabel, string Status, DateTime? Start, DateTime? End, bool Mandate,
        string? StartPrecision, string? EndPrecision, string ReferencesJson,
        string OrganizationKey, string Organization, string OrganizationLocator, string Given, string Family, string HolderLocator,
        bool HasAppointment, bool HasPriorOpinion, string? ProofLocatorsJson)
    {
        public override string ToString() => nameof(StoredPosition);
    }

    // Only the accepted snapshot can supply an omitted exercise. Never copy a citation to different bytes.
    private static async Task<IReadOnlyList<Observation>?> RetainAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IEnumerable<StoredPosition> previous,
        IReadOnlyList<Observation> incoming, MobilityApproval approval, Capture current, HashSet<string> replacements,
        Dictionary<string, PositionObservation> verified, CancellationToken token)
    {
        var retained = incoming.ToDictionary(o => o.Evidence.ExternalId);
        var person = incoming.OfType<PersonObservation>().Single();
        foreach (var old in previous)
        {
            var samePdf = old.Sha256 == approval.DocumentSha256;
            if (old.Visible && !retained.ContainsKey(old.Key) && replacements.Remove(old.Key))
                continue;
            if (!old.Visible && !samePdf)
                continue;
            if (person.GivenName != old.Given || person.FamilyName != old.Family ||
                samePdf && (old.Producer != current.Producer || old.License != current.License ||
                    old.Visible && !MobilityAdmission.Covers(current.Analysis.Input, approval.PublicLines,
                        old.ProofLocatorsJson is { } locators ? JsonSerializer.Deserialize<string[]>(locators)! :
                            [old.HolderLocator, old.Locator, old.OrganizationLocator])))
                return null;

            // An earlier approval on the same bytes must never support a different
            // classification or status. The exact locator also covers old keys
            // whose fingerprint included the status.
            var matches = incoming.OfType<PositionObservation>().Where(p => old.Visible && p.Evidence.IsPublic &&
                (p.Evidence.ExternalId == old.Key || p.Evidence.SourceRecordId == old.Anchor ||
                 samePdf && p.Evidence.Locator == old.Locator &&
                 p.OrganizationKey == old.OrganizationKey && p.Title == old.Title)).ToArray();
            if (matches.Length > 1 || samePdf && matches is [var candidate] && (candidate.TemporalStatus != old.Status ||
                    !await PositionTypeCatalog.MatchesAdmittedTypeAsync(connection, transaction, candidate, old.Kind, old.TypeLabel, token)))
                return null;

            if (samePdf && matches is [var classified] && classified.PositionTypeLabel is not null && old.Kind != "documented_position")
            {
                // Preserve the admitted code when the new reading supplies its label again.
                classified = classified with { PositionKind = old.Kind };
                matches[0] = classified;
                retained[classified.Evidence.ExternalId] = classified;
            }

            if (retained.TryGetValue(old.Key, out var same) && same is PositionObservation position &&
                (!old.Visible || (old.Start is null || position.EffectiveFrom is not null) &&
                 (old.End is null || position.EffectiveTo is not null) && (!old.Mandate || position.Mandate is not null)))
                continue;
            if (!samePdf)
                return null;

            var start = old.Start is { } from ? DateOnly.FromDateTime(from) : (DateOnly?)null;
            var end = old.End is { } to ? DateOnly.FromDateTime(to) : (DateOnly?)null;
            var startPrecision = old.StartPrecision;
            var endPrecision = old.EndPrecision;
            var kind = old.Kind;
            var mandate = old.Mandate ? CabinetMandates.Exercise(old.Title, old.Organization) : null;
            // An omitted bound cannot split the same independently identified exercise in two.
            if (matches is [var match])
            {
                if (match.EffectiveFrom is { } s && start is not null && s != start ||
                    match.EffectiveTo is { } e && end is not null && e != end)
                    return null;
                retained.Remove(match.Evidence.ExternalId);
                verified.Remove(match.Evidence.ExternalId);
                verified.Add(old.Key, match);
                start ??= match.EffectiveFrom;
                end ??= match.EffectiveTo;
                startPrecision = MorePrecise(startPrecision, match.EffectiveFromPrecision);
                endPrecision = MorePrecise(endPrecision, match.EffectiveToPrecision);
                if (match.Mandate is not null)
                {
                    mandate = match.Mandate;
                    kind = match.PositionKind;
                }
                if (start > end)
                    return null;
            }
            ObservationEvidence Evidence(string id, string locator) => new(id, locator,
                old.Visible ? "official_record" : "assertion", person.Evidence.ObservedOn, [], old.Visible);
            if (!retained.TryGetValue(old.OrganizationKey, out var employer) || old.Visible && !employer.Evidence.IsPublic)
                retained[old.OrganizationKey] = new OrganizationObservation(Evidence(old.OrganizationKey, old.OrganizationLocator),
                    old.OrganizationKey, old.Organization, "documented_organization", "unknown", null, [], []);
            retained.Add(old.Key, new PositionObservation(Evidence(old.Key, old.Locator) with
            { SourceRecordId = old.Anchor, References = JsonSerializer.Deserialize<string[]>(old.ReferencesJson)! },
                person.SourceEntityId, old.OrganizationKey, old.Title, kind, old.Status, start, end, mandate,
                startPrecision, endPrecision, PositionTypeLabel: old.ProposedType));
        }
        return retained.Values.ToArray();

        static string? MorePrecise(string? earlier, string? later) =>
            earlier == "day" || later == "day" ? "day" : earlier == "month" || later == "month" ? "month" : earlier ?? later;
    }

    internal async Task<SnapshotResult?> FindAdmissionAsync(string requestKey, MobilityApproval approval, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        var replay = await connection.QuerySingleOrDefaultAsync<Admission>(new CommandDefinition("""
            SELECT batch.id AS "BatchId", batch.revision AS "Revision", attempt.id AS "AttemptId",
                   attempt.model, attempt.request_json AS "Request", attempt.response_json AS "Response",
                   (SELECT json_agg(DISTINCT coalesce(citation.locator, o.locator))::text
                    FROM ingestion.observation o
                    LEFT JOIN knowledge.mobility_position_citations(batch.id) citation ON citation.observation_id = o.id
                    WHERE o.batch_id = batch.id AND o.visibility = 'public') AS "Published"
            FROM knowledge.enrichment_request AS request
            JOIN knowledge.document_analysis_binding AS binding
              ON (binding.kind, binding.request_key, binding.input_revision, binding.documentary_generation) =
                 (request.kind, request.request_key, request.input_revision, request.documentary_generation)
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            JOIN ingestion.batch AS batch ON batch.id = binding.admitted_batch_id
            JOIN ingestion.source_scope AS accepted ON (accepted.source, accepted.scope, accepted.revision) =
                (batch.source, batch.publication_scope, batch.revision)
            JOIN knowledge.published_revision AS published ON (published.source, published.scope, published.revision) =
                (accepted.source, accepted.scope, accepted.revision) AND published.visible
            JOIN events.event_journal AS event ON event.import_id = batch.id
            JOIN events.consumer_receipts AS receipt ON receipt.event_id = event.event_id AND receipt.consumer_name = @Consumer
            WHERE request.kind = @Kind AND request.request_key = @requestKey
              AND binding.withdrawn_at IS NULL AND binding.document_sha256 = @DocumentSha256
              AND attempt.status = 'response_received' AND attempt.payload_redacted_at IS NULL
              AND attempt.request_sha256 = encode(sha256(convert_to(attempt.request_json, 'UTF8')), 'hex')
            """, new { Kind, requestKey, approval.DocumentSha256, Consumer = Knowledge.IdentityProjection.ConsumerName },
            cancellationToken: token));
        if (replay is null || Read(replay.AttemptId, replay.Model, replay.Request, replay.Response) is not { } analysis ||
            MobilityAdmission.Read(analysis, $"{Kind}:{requestKey}", approval) is null || replay.Published is null ||
            !MobilityAdmission.Covers(analysis.Input, approval.PublicLines, JsonSerializer.Deserialize<string[]>(replay.Published)!))
            return null;
        return new SnapshotResult(replay.BatchId, replay.Revision, "unchanged", 0);
    }

    private sealed record Admission(Guid BatchId, long Revision, Guid AttemptId, string Model, string Request, string Response, string? Published)
    {
        public override string ToString() => nameof(Admission);
    }

    internal async Task<Capture?> ReadArchivedAsync(EnrichmentClaim claim, string approvedSha256, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        return await ReadLockedAsync(connection, transaction, claim, approvedSha256, token);
    }

    private static async Task<Capture?> ReadLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EnrichmentClaim claim, string approvedSha256, CancellationToken token, string? firstKey = null)
    {
        if (claim.Kind != Kind || !Guid.TryParse(claim.Continuation, out var attemptId))
            return null;

        await connection.ExecuteAsync(new CommandDefinition("""
            SELECT key FROM ingestion.source WHERE key IN ('ethics', @Kind) ORDER BY key FOR NO KEY UPDATE
            """, new { Kind }, transaction, cancellationToken: token));
        if (!await EnrichmentQueue.LockCurrentAsync(connection, transaction, claim, token))
            return null;

        // A private capture has its own scope. Only an independently admitted batch can own the public scope.
        var archive = await connection.QuerySingleOrDefaultAsync<Archive>(new CommandDefinition("""
            SELECT opinion.opinion_number AS "Number", to_char(opinion.opinion_on, 'YYYY-MM-DD') AS "Day",
                   opinion.category, opinion.reference_url AS "Url", catalogue.producer, catalogue.license,
                   binding.document_version AS "Version", binding.admitted_batch_id AS "Admitted",
                   current.revision AS "CurrentRevision",
                   attempt.model, attempt.contract_version AS "Contract", attempt.request_json AS "Request", attempt.response_json AS "Response",
                   attempt.id AS "AttemptId", binding.binding_id AS "BindingId", attempt.reuse_key AS "ReuseKey"
            FROM knowledge.document_analysis_binding AS binding
            JOIN knowledge.document_analysis_attempt AS attempt ON attempt.id = binding.attempt_id
            JOIN ingestion.ethics_opinion_observation AS opinion ON opinion.observation_id = binding.catalogue_observation_id
            JOIN ingestion.batch AS edition ON edition.id = opinion.batch_id
            JOIN ingestion.source AS source ON (source.key, source.revision) = (edition.source, edition.revision)
            JOIN read_model.prevention_proof AS proof ON proof.id = opinion.observation_id
            JOIN ingestion.document AS catalogue ON catalogue.id = edition.document_id
            LEFT JOIN ingestion.batch AS capture ON capture.id = binding.proposal_batch_id
            LEFT JOIN ingestion.document AS document ON document.id = capture.document_id
            LEFT JOIN ingestion.source_scope AS current ON (current.source, current.scope) = (binding.kind, binding.request_key)
            WHERE (binding.kind, binding.request_key, binding.input_revision,
                   binding.documentary_generation, binding.document_sha256) =
                  (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @approvedSha256)
              AND (CAST(@firstKey AS text) IS NULL AND attempt.id = @attemptId OR attempt.reuse_key = @firstKey)
              AND binding.withdrawn_at IS NULL AND attempt.payload_redacted_at IS NULL
              AND attempt.status = 'response_received'
              AND ((attempt.schema_version = '9' AND attempt.prompt_version IN ('10', '11')
                    AND attempt.contract_version = 'hatvp-mobility-observations-v4-excerpt-p' || attempt.prompt_version || '-fields-sol')
                   OR (attempt.model = @Model AND attempt.schema_version = '10' AND (
                       (attempt.contract_version, attempt.prompt_version) IN ((@LunaContract, '12'),
                           (@FirstContract, '13'), (@AttestationContract, '14')))))
              AND attempt.request_sha256 = encode(sha256(convert_to(attempt.request_json, 'UTF8')), 'hex')
              AND (edition.source, edition.revision, proof.external_id) = ('ethics', binding.input_revision, binding.request_key)
              AND catalogue.url = @CatalogueUrl AND opinion.reference_url = ANY(proof.document_references)
              AND opinion.category = ANY(@categories)
              AND binding.document_version = 'responses:2:3:' || to_char(opinion.opinion_on, 'YYYY-MM-DD')
              AND (attempt.contract_version IN (@LunaContract, @FirstContract, @AttestationContract) AND binding.proposal_batch_id IS NULL OR (
                   capture.source = binding.kind
                   AND capture.publication_scope = binding.request_key || ':responses:' || replace(attempt.id::text, '-', '')
                   AND document.external_id = binding.kind || ':' || capture.publication_scope
                   AND document.version = binding.document_version || ':capture:' || capture.revision
                   AND document.sha256 = binding.document_sha256 AND document.url = opinion.reference_url
                   AND document.producer = catalogue.producer AND document.license = catalogue.license AND document.license <> ''
                   AND NOT EXISTS (SELECT FROM events.event_journal WHERE import_id = capture.id)
                   AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = capture.id AND visibility <> 'restricted')
              ))
              AND ((current.scope IS NULL AND binding.admitted_batch_id IS NULL) OR EXISTS (
                  SELECT FROM knowledge.scope_projection AS projected
                  JOIN ingestion.batch AS admitted ON (admitted.source, admitted.publication_scope, admitted.revision) =
                      (projected.source, projected.scope, projected.revision)
                  JOIN ingestion.document AS active ON active.id = admitted.document_id
                  WHERE (projected.source, projected.scope, projected.revision) = (current.source, current.scope, current.revision)
                    AND active.url = opinion.reference_url AND active.external_id = binding.kind || ':' || binding.request_key
                    AND ((admitted.id = binding.admitted_batch_id AND active.sha256 = binding.document_sha256
                          AND active.version = binding.document_version || ':capture:' || admitted.revision)
                         OR (binding.admitted_batch_id IS NULL AND active.version LIKE 'rules:%'
                             AND (active.sha256, active.producer, active.license) =
                                 (binding.document_sha256, catalogue.producer, catalogue.license)
                             AND admitted.received = 0 AND admitted.rejected = 0
                             AND NOT EXISTS (SELECT FROM ingestion.observation WHERE batch_id = admitted.id)
                             AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = active.id)
                             AND EXISTS (
                                 SELECT FROM events.event_journal AS event
                                 JOIN events.consumer_receipts AS receipt USING (event_id)
                                 WHERE event.import_id = admitted.id AND receipt.consumer_name = @Consumer))
                         OR (binding.admitted_batch_id IS NULL AND EXISTS (
                             SELECT FROM knowledge.document_analysis_binding AS prior
                             WHERE (prior.kind, prior.request_key, prior.admitted_batch_id) =
                                   (binding.kind, binding.request_key, admitted.id)
                               AND prior.document_sha256 = active.sha256
                               AND (prior.withdrawn_at IS NULL OR EXISTS (
                                   SELECT FROM knowledge.published_revision live
                                   WHERE (live.source, live.scope, live.revision) =
                                         (current.source, current.scope, current.revision) AND live.visible))
                               AND (prior.input_revision, prior.documentary_generation) <
                                   (binding.input_revision, binding.documentary_generation)
                         )))
              ))
              AND NOT knowledge.hatvp_analysis_withdrawn(opinion.observation_id, binding.request_key,
                  binding.document_version, binding.document_sha256, attempt.id)
            FOR SHARE OF binding, attempt
            """, new
        {
            attemptId,
            firstKey,
            MobilityReadingInstructions.FirstContract,
            MobilityReadingInstructions.AttestationContract,
            Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            approvedSha256,
            Model = LunaResponses.Model,
            LunaContract,
            Consumer = Knowledge.IdentityProjection.ConsumerName,
            categories = EthicsConnector.MobilityCategories,
            EthicsConnector.CatalogueUrl
        }, transaction, cancellationToken: token));

        if (archive is null || !Uri.TryCreate(archive.Url, UriKind.Absolute, out var url) ||
            !HatvpMobilityOpinionConnector.IsOfficialPdf(url))
            return null;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));
        if (claim.RequestKey != $"{EthicsConnector.Source}:{archive.Number}:{hash}")
            return null;

        var analysis = Read(archive.AttemptId, archive.Model, archive.Request, archive.Response);
        if (analysis is null || (archive.Contract is LunaContract or MobilityReadingInstructions.FirstContract or
            MobilityReadingInstructions.AttestationContract) && !MobilityAdmission.MatchesHeader(analysis))
            return null;
        var instructions = archive.Contract switch
        {
            MobilityReadingInstructions.FirstContract => MobilityReadingInstructions.FirstInstructions,
            MobilityReadingInstructions.AttestationContract => MobilityReadingInstructions.AttestationInstructions,
            _ => null
        };
        if (instructions is not null && !HasValue(JsonElement.Parse(archive.Request), "instructions", instructions))
            return null;
        var input = analysis.Input;
        return HasValue(input, "producer", archive.Producer) && HasValue(input, "opinion_number", archive.Number) &&
            HasValue(input, "opinion_on", archive.Day) && HasValue(input, "category", archive.Category) &&
            input.TryGetProperty("excerpts", out var excerpts) && excerpts.ValueKind == JsonValueKind.Array &&
            excerpts.GetArrayLength() > 0 && analysis.Result.TryGetProperty("observations", out var observations) &&
            observations.ValueKind == JsonValueKind.Array ? new Capture(analysis, archive.Url, archive.Producer,
                archive.License, archive.Number, archive.Version, archive.Admitted, archive.CurrentRevision, approvedSha256,
                archive.Contract, archive.ReuseKey, archive.BindingId) : null;
    }

    private sealed record Archive(string Number, string Day, string Category, string Url, string Producer,
        string License, string Version, Guid? Admitted, long? CurrentRevision, string Model,
        string Contract, string Request, string Response, Guid AttemptId, Guid BindingId, string ReuseKey)
    {
        public override string ToString() => nameof(Archive);
    }
}
