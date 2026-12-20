using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class ParliamentaryHearingImport
{
    private sealed record ApprovedCapture(string Grant, string GrantSha256, DocumentTransfer Right, string[] Passages,
        string[] Locators, ObservationDocument Document, HearingReference? Hearing, ReportPage? ReportPage)
    {
        public override string ToString() => nameof(ApprovedCapture);
    }

    internal async Task<bool> CaptureAsync(string source, HearingAsset asset, string origin, CancellationToken token)
    {
        var document = asset.Document;
        var aliases = new[] { asset.Scope, asset.Cover, document.Url, document.Sha256 }.Distinct(StringComparer.Ordinal).Order().ToArray();
        var grants = configuration.GetSection(Authorizations(source)).GetChildren().ToArray();
        List<ApprovedCapture> approved = [];
        foreach (var grant in grants)
        {
            if (grant["Id"] is not { } id || GrantRight(source, id, document.Sha256) is not { } right || asset.Select(id) is not { Length: > 0 } selected)
                continue;
            if (await PrepareCaptureAsync(source, asset, id, right, selected, token) is { } capture)
                approved.Add(capture);
        }

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, source, token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        if (await db.ExecuteScalarAsync<bool>(Command("""
            SELECT EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source
                AND ((scope = 'document' AND external_id = ANY(@aliases)) OR (scope = 'observation' AND external_id = @scope)))
            """, new { source, aliases, scope = asset.Scope })))
            return false;

        var version = CatalogueVersion(asset);
        var catalogueId = await StoreDocumentAsync(document with { Version = version }, aliases, null);
        var current = await db.QuerySingleOrDefaultAsync<long?>(Command("""
            SELECT document_id FROM ingestion.hearing_report_capture WHERE source = @source AND report_key = @scope
            """, new { source, scope = asset.Scope }));
        var updated = await db.ExecuteAsync(Command("""
            INSERT INTO ingestion.hearing_report_capture (source, report_key, document_id, deposited_on, cover_url, discovery, seen_at)
            VALUES (@source, @scope, @catalogueId, @deposited, @Cover, @origin, @collected)
            ON CONFLICT (source, report_key) DO UPDATE SET document_id = EXCLUDED.document_id,
                deposited_on = EXCLUDED.deposited_on, cover_url = EXCLUDED.cover_url,
                discovery = CASE WHEN ingestion.hearing_report_capture.document_id = EXCLUDED.document_id
                    THEN ingestion.hearing_report_capture.discovery ELSE EXCLUDED.discovery END,
                seen_at = greatest(ingestion.hearing_report_capture.seen_at, EXCLUDED.seen_at)
            WHERE ingestion.hearing_report_capture.seen_at <= EXCLUDED.seen_at
            """, new
        {
            source,
            scope = asset.Scope,
            catalogueId,
            deposited = asset.DepositedOn?.ToDateTime(TimeOnly.MinValue),
            asset.Cover,
            origin,
            collected = document.CollectedAt
        }));
        if (updated != 1)
            return false;

        foreach (var item in approved)
        {
            if (!Permitted(source, item.Grant, item.GrantSha256, item.Right))
                continue;
            var captureDoc = item.Document;
            var captureAliases = aliases.Concat(item.Locators.Select(locator => document.Url + "#" + locator))
                .Concat(item.Locators.Select(locator => document.Url + "#" + locator.Split('@', '&')[0]))
                .Concat([captureDoc.ExternalId, captureDoc.Url, captureDoc.Url.Split('#')[0], captureDoc.Sha256])
                .Concat(item.Hearing is { } hearing ? [document.Url + "#" + hearing.Session] : Array.Empty<string>())
                .Concat(item.ReportPage is { } page ? [page.HtmlUrl, page.HtmlUrl.Split('#')[0], page.HtmlSha256] : Array.Empty<string>())
                .Distinct(StringComparer.Ordinal).Order().ToArray();
            var rowAliases = item.Locators.Select(locator => document.Url + "#" + locator)
                .Concat([asset.Scope, captureDoc.ExternalId]).Distinct(StringComparer.Ordinal).ToArray();
            if (await db.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (SELECT FROM ingestion.withdrawal WHERE source = @source
                    AND ((scope = 'document' AND external_id = ANY(@captureAliases)) OR
                         (scope = 'observation' AND external_id = ANY(@rowAliases))))
                """, new { source, captureAliases, rowAliases })))
                continue;
            var input = JsonSerializer.Serialize(new
            {
                Contract = "document-v1",
                RequiresPermission = true,
                Authorization = item.Right.Reference,
                item.Right.Destination,
                Passages = item.Passages,
                Locators = item.Locators,
                Groups = Array.Empty<object>(),
                Notice = new DocumentNotice(document.Producer, document.License),
                Aliases = captureAliases.Select(key => "document:" + key).Concat(rowAliases.Select(key => "observation:" + key)),
                HearingGrantId = item.Grant,
                HearingGrantSha256 = item.GrantSha256,
                HearingCatalogueDocumentId = catalogueId,
                DepositedOn = asset.DepositedOn,
                item.Hearing,
                item.ReportPage,
                HearingAnnex = item.Hearing is null && item.ReportPage is null ?
                    new HearingAnnexProof(asset.Scope, document.Url, asset.Cover, item.Locators, asset.DepositedOn) : null
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var documentId = await StoreDocumentAsync(captureDoc, captureAliases, input);
            var approval = await db.QuerySingleOrDefaultAsync<DocumentApproval>(Command("""
                SELECT id AS "DocumentId", sha256 AS "Sha256", input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading WHERE id = @documentId
                """, new { documentId }));
            if (approval is not null)
                await DocumentAdmission.ScheduleAsync(db, tx, approval, token);
        }
        await tx.CommitAsync(token);
        return current != catalogueId;

        async Task<long> StoreDocumentAsync(ObservationDocument item, string[] withdrawalAliases, string? input)
        {
            var args = new
            {
                source,
                item.ExternalId,
                item.Version,
                item.Producer,
                item.Title,
                item.Url,
                item.License,
                item.CollectedAt,
                published = item.PublishedOn?.ToDateTime(TimeOnly.MinValue),
                item.Sha256,
                ProviderUpdatedAt = item.ProviderUpdatedAt?.ToUniversalTime(),
                withdrawalAliases,
                input
            };
            await db.ExecuteAsync(Command("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                    collected_at, published_on, sha256, provider_updated_at, withdrawal_aliases, analysis_input)
                VALUES (@source, @ExternalId, @Version, @Producer, @Title, @Url, @License, @CollectedAt,
                    @published, @Sha256, @ProviderUpdatedAt, @withdrawalAliases, @input::jsonb)
                ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                """, args));
            return await db.ExecuteScalarAsync<long>(Command("""
                SELECT id FROM ingestion.document WHERE (source, external_id, version, sha256) = (@source, @ExternalId, @Version, @Sha256)
                """, args));
        }
    }

    private async Task<ApprovedCapture?> PrepareCaptureAsync(string source, HearingAsset asset, string grant,
        DocumentTransfer right, HearingPassage[] selected, CancellationToken token)
    {
        var document = asset.Document;
        var passages = selected.Select(p => p.Text).ToArray();
        var locators = selected.Select(p => p.Locator).ToArray();
        var key = asset.Scope + ":reading:" + DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            grant,
            right.Reference,
            right.Destination,
            document.Version,
            document.PublishedOn,
            document.ProviderUpdatedAt,
            document.Title,
            document.Producer,
            document.License,
            asset.DepositedOn,
            asset.Cover
        }));
        var edition = document with { ExternalId = key, Version = "hearing-reading:" + DocumentExtraction.Digest(grant) };
        HearingReference? hearing = null;
        ReportPage? page = null;
        if (asset.Scope.StartsWith("/compte-rendu-commissions/", StringComparison.Ordinal) || selected.Any(p => p.Hearing is not null))
        {
            if (source != SenateSource || selected is not [var date, { Hearing: { } reference }] || date.Locator != reference.DateAnchor)
                return null;
            hearing = reference;
            edition = edition with { Url = document.Url + "#" + reference.Paragraph };
        }
        var parts = grant.Split('|');
        if (parts.Length == 3)
        {
            if (source != AssembleeSource || !parts[2].StartsWith("page:", StringComparison.Ordinal) ||
                !int.TryParse(parts[2][5..], CultureInfo.InvariantCulture, out var number) || number <= 0 ||
                !ReadPageLocators(locators, out var anchor, out var paragraphs))
                return null;
            var pdf = await assembly.ReadPdfAsync(asset.Scope, token);
            var sha = Convert.ToHexStringLower(SHA256.HashData(pdf));
            var url = document.Url[..^5] + $".pdf#page={number}";
            page = new(number, document.Sha256, document.Url + "#" + anchor, paragraphs);
            if (!page.Matches(pdf, sha, url, passages))
                return null;
            edition = edition with { Url = url, Sha256 = sha, Version = "assembly-page:" + document.Sha256 };
        }
        return new(grant, document.Sha256, right, passages, locators, edition, hearing, page);
    }

    private static bool ReadPageLocators(string[] locators, out string anchor, out int[] paragraphs)
    {
        anchor = "";
        paragraphs = new int[locators.Length];
        for (var index = 0; index < locators.Length; index++)
        {
            var parts = locators[index].Split('@');
            if (parts is not [var section, var ordinal] || !ordinal.StartsWith('p') ||
                !int.TryParse(ordinal.AsSpan(1), CultureInfo.InvariantCulture, out paragraphs[index]) ||
                paragraphs[index] <= 0 || index > 0 && (section != anchor || paragraphs[index] <= paragraphs[index - 1]))
                return false;
            anchor = section;
        }
        return true;
    }

    private DocumentTransfer? GrantRight(string source, string id, string hash)
    {
        if (ReviewedSplit(source, id, hash) is { } split &&
            (source != AssembleeSource || HearingSplitApproval.Parse(split) is not { } approval ||
                id.Split('|') is not [_, var locators] || !locators.Split(',').Contains(approval.Locator, StringComparer.Ordinal)))
            return null;
        return DocumentTransfer.Find(configuration, Authorizations(source), id, hash, publication: true,
            extraFields: ["PublishFields", "ReviewedSplit"]);
    }

    private bool Permitted(string source, string id, string hash, DocumentTransfer right) => GrantRight(source, id, hash) == right;

    private string? PublicationFields(string source, string id, string hash) =>
        configuration.GetSection(Authorizations(source)).GetChildren().Where(g => g["Id"] == id && g["Sha256"] == hash)
            .Take(2).ToArray() is [var grant] ? grant["PublishFields"] : null;

    private string? ReviewedSplit(string source, string id, string hash) =>
        configuration.GetSection(Authorizations(source)).GetChildren().Where(g => g["Id"] == id && g["Sha256"] == hash)
            .Take(2).ToArray() is [var grant] ? grant["ReviewedSplit"] : null;

    public async Task<string> EnrichAsync(string kind, CancellationToken token)
    {
        if (kind is AssembleeSearch or SenateSearch)
            return await SearchAsync(kind, token);
        if (!IsSource(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        var source = kind;
        await using var db = await dataSource.OpenConnectionAsync(token);
        var grants = configuration.GetSection(Authorizations(source)).GetChildren()
            .Where(grant => grant["Id"] is { } id && grant["Sha256"] is { } hash &&
                GrantRight(source, id, hash) is not null)
            .ToArray();
        await RefreshAuthorizedAsync(source, grants, token);
        // A release can be extended after extraction. Reopen this exact
        // edition only when the reviewed fields or the approved split change.
        foreach (var grant in grants.Where(g => HearingRelease.ValidFields(g["PublishFields"]) &&
                     bool.TryParse(g["MayPublish"], out var mayPublish) && mayPublish))
            await RecheckReleaseAsync(db, source, grant, token);

        var pending = await DocumentAdmission.DueAsync(db, source, "HearingGrantId", "HearingGrantSha256", grants, token);
        var processed = 0;
        var admitted = false;
        foreach (var (id, _, _) in pending.Take(20))
        {
            var row = await db.QuerySingleOrDefaultAsync<ReadingCapture>(new CommandDefinition("""
                SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256",
                    d.analysis_input->>'HearingGrantId' AS "Id", d.analysis_input->>'HearingGrantSha256' AS "GrantSha",
                    d.analysis_input->>'Authorization' AS "Authorization", d.analysis_input->>'Destination' AS "Destination",
                    (d.analysis_input->'HearingAnnex')::text AS "Annex", (d.analysis_input->'Passages')::text AS "Passages",
                    least(original.published_on, (original.collected_at AT TIME ZONE 'Europe/Paris')::date)::text AS "KnownBy",
                    original.published_on::timestamp AS "PublishedOn", original.provider_updated_at AS "ProviderUpdatedAt",
                    original.title AS "Title", original.producer AS "Producer", original.license AS "License",
                    (d.analysis_input->'Hearing')::text AS "Hearing", (d.analysis_input->'ReportPage')::text AS "Page",
                    (d.analysis_input->'Locators')::text AS "Locators", original.version AS "Version", original.url AS "Url",
                    c.report_key AS "Scope", c.cover_url AS "Cover", c.deposited_on::timestamp AS "DepositedOn", catalogue.url AS "CatalogueUrl"
                FROM ingestion.available_document_reading d
                JOIN ingestion.document original ON original.id = d.id
                JOIN ingestion.hearing_report_capture c ON c.document_id = (d.analysis_input->>'HearingCatalogueDocumentId')::bigint
                JOIN ingestion.document catalogue ON catalogue.id = c.document_id
                WHERE d.id = @id AND d.source = @source
                """, new { id, source }, cancellationToken: token));
            if (row is null)
            {
                await DocumentAdmission.FinishAsync(db, null, [id], "superseded", token);
                continue;
            }
            var right = GrantRight(source, row.Id, row.GrantSha);
            if (right is null || right.Reference != row.Authorization || right.Destination != row.Destination)
                continue;
            bool Allowed() => Permitted(source, row.Id, row.GrantSha, right);
            var approval = new DocumentApproval(row.DocumentId, row.Sha256, row.InputSha256);
            var (outcome, request) = await extraction.ReadAsync(approval, Allowed, token, requireCurrentEdition: false);
            if (outcome == "normalized" && request is not null && Allowed())
            {
                var fields = PublicationFields(source, row.Id, row.GrantSha);
                if (right.MayPublish && HearingRelease.ValidFields(fields) &&
                    (row.Annex is not null || row.Page is not null || row.Hearing is not null && fields == HearingRelease.DatedAffiliation))
                {
                    var released = await AdmitHearingAsync(db, source, row, approval, request, right, fields!, token);
                    admitted |= released;
                }
                else if (await DocumentExtraction.ReconcileAsync(db, approval, request, token) == "normalized" && Allowed())
                {
                    await DocumentAdmission.FinishAsync(db, null, [id], "review-pending", token);
                    processed++;
                }
            }
            else if (outcome is "no-anchored-fact" or "withdrawn" or "openai-rejected")
                await DocumentAdmission.FinishAsync(db, null, [id], outcome, token);
        }
        if (admitted)
            return "accepted";
        if (processed > 0)
            return "review-pending";
        return source == SenateSource ? await ReplayArchivedSenateAsync(dataSource, token) : "unchanged";
    }

    private static Task RecheckReleaseAsync(NpgsqlConnection db, string source, IConfigurationSection grant,
        CancellationToken token)
    {
        var fields = grant["PublishFields"];
        var fingerprint = DocumentExtraction.Digest(JsonSerializer.Serialize(new { version = 1, fields, split = grant["ReviewedSplit"] }));
        return db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request q
            SET admission_fingerprint = @fingerprint,
                next_attempt_at = CASE WHEN q.outcome IN ('review-pending', 'unverified', 'admitted', 'no-anchored-fact')
                                       THEN statement_timestamp() ELSE q.next_attempt_at END,
                outcome = CASE WHEN q.outcome IN ('review-pending', 'unverified', 'admitted', 'no-anchored-fact')
                               THEN NULL ELSE q.outcome END
            FROM ingestion.available_document_reading d
            WHERE q.kind = 'document-admission' AND q.input_revision = d.id AND d.source = @source
              AND q.admission_fingerprint IS DISTINCT FROM @fingerprint
              AND (d.analysis_input ? 'HearingAnnex' OR d.analysis_input ? 'ReportPage'
                   OR (d.analysis_input ? 'Hearing' AND @fields = @dated))
              AND (d.analysis_input->>'HearingGrantId', d.analysis_input->>'HearingGrantSha256',
                   d.analysis_input->>'Authorization', d.analysis_input->>'Destination') = (@id, @hash, @reference, @destination)
            """, new
        {
            source,
            id = grant["Id"],
            hash = grant["Sha256"],
            reference = grant["Reference"],
            destination = grant["Destination"],
            dated = HearingRelease.DatedAffiliation,
            fields,
            fingerprint
        }, cancellationToken: token));
    }

    private async Task<bool> AdmitHearingAsync(NpgsqlConnection db, string source, ReadingCapture row, DocumentApproval approval,
        string request, DocumentTransfer right, string fields, CancellationToken token)
    {
        var annex = row.Annex is null ? null : JsonSerializer.Deserialize<HearingAnnexProof>(row.Annex);
        var hearing = row.Hearing is null ? null : JsonSerializer.Deserialize<HearingReference>(row.Hearing);
        var page = row.Page is null ? null : JsonSerializer.Deserialize<ReportPage>(row.Page);
        var locators = JsonSerializer.Deserialize<string[]>(row.Locators)!;
        var proof = annex ?? new HearingAnnexProof(row.Scope, row.CatalogueUrl, row.Cover, locators,
            row.DepositedOn is { } deposit ? DateOnly.FromDateTime(deposit) : null);
        var split = ReviewedSplit(source, row.Id, row.GrantSha);
        if (split is not null && (source != AssembleeSource || annex is null || HearingSplitApproval.Parse(split) is not { } splitApproval ||
                !annex.Locators.Contains(splitApproval.Locator, StringComparer.Ordinal)))
            return false;
        bool Allowed() => Permitted(source, row.Id, row.GrantSha, right) &&
            PublicationFields(source, row.Id, row.GrantSha) == fields && ReviewedSplit(source, row.Id, row.GrantSha) == split;
        var answer = await db.QuerySingleOrDefaultAsync<(Guid Attempt, string Facts, string Raw)>(new CommandDefinition("""
            SELECT n.attempt_id, n.facts::text, raw.anchored_facts::text
            FROM knowledge.document_normalized_facts n
            JOIN knowledge.document_raw_facts raw ON (raw.input_document_id, raw.id) = (n.document_id, n.raw_attempt_id)
            WHERE (n.document_id, n.request_key) = (@DocumentId, @request)
            """, new { approval.DocumentId, request }, cancellationToken: token));
        if (answer.Facts is null || !Allowed())
            return false;
        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, JsonSerializerOptions.Web)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw)!;
        var passages = JsonSerializer.Deserialize<string[]>(row.Passages)!;
        var verification = await extraction.VerifyAsync(approval, HearingAdmission.Question(facts, raw),
            split is not null ? PositionReviewKind.HearingSplit : PositionReviewKind.Hearing, Allowed, token);
        if (verification is not { Outcome: "verified", Attempt: { } review } || !Allowed())
        {
            if (verification.Outcome is "no-anchored-fact" or "openai-rejected" or "withdrawn")
                await DocumentAdmission.FinishAsync(db, null, [row.DocumentId], verification.Outcome, token);
            return false;
        }
        var fingerprint = DocumentExtraction.Digest(answer.Facts);
        var (edition, pdf) = await ReadEvidenceAgainAsync(source, proof, hearing, page, token);
        if (edition is null || !Allowed())
        {
            await DocumentAdmission.FinishAsync(db, null, [row.DocumentId], "evidence-pending", token);
            return false;
        }
        var release = new HearingRelease(row.Id, row.GrantSha, right, fields, edition, Allowed, split, pdf);
        if (!release.Matches(annex, hearing, page, row.Version, row.Url, approval.Sha256, passages, locators,
            row.Id, row.GrantSha, row.Authorization, row.Destination,
            row.PublishedOn, row.ProviderUpdatedAt, row.Title, row.Producer, row.License))
        {
            await DocumentAdmission.FinishAsync(db, null, [row.DocumentId], "evidence-pending", token);
            return false;
        }
        var publications = HearingAdmission.Publications(answer.Attempt, fingerprint, review, facts, raw, verification.Witnesses,
            proof, passages, DateOnly.ParseExact(row.KnownBy, "yyyy-MM-dd", CultureInfo.InvariantCulture), fields, split, edition, hearing, page);
        if (publications.Length == 0)
        {
            await DocumentAdmission.FinishAsync(db, null, [row.DocumentId], "unverified", token);
            return false;
        }
        var checks = publications.SelectMany(p => p.Facts).ToArray();
        if (await DocumentExtraction.ReconcileAsync(db, approval, request, token, checks, fingerprint) != "normalized")
            return false;

        var admission = new DocumentAdmission(dataSource);
        var accepted = 0;
        Guid? receipt = null;
        foreach (var publication in publications)
        {
            if (await admission.AcceptHearingAsync(approval, publication, release, token) is not { } result)
                continue;
            accepted++;
            if (result.BatchId is { } batch)
                receipt = ObservationBatchAccepted.Create(batch, source, result.Revision).EventId;
        }
        if (Allowed())
            await DocumentAdmission.FinishAsync(db, null, [row.DocumentId], accepted == publications.Length ? "admitted" : "evidence-pending", token, eventId: receipt);
        return accepted > 0;
    }

    private async Task<(HearingAsset? Edition, byte[]? Pdf)> ReadEvidenceAgainAsync(string source, HearingAnnexProof proof,
        HearingReference? hearing, ReportPage? page, CancellationToken token)
    {
        try
        {
            if (source == AssembleeSource && proof.DepositedOn is { } deposit)
            {
                var report = await assembly.ReadDepositedReportAsync(deposit, proof.Scope, token);
                if (report is not null)
                    return (await assembly.ReadAssetAsync(report, token), page is null ? null : await assembly.ReadPdfAsync(proof.Scope, token));
            }
            if (source == SenateSource)
            {
                var url = new Uri(proof.Url);
                var read = hearing is not null ? await senate.ReadCommissionMinutesAsync(url, token) :
                    url.AbsolutePath.EndsWith(".pdf", StringComparison.Ordinal) ?
                        await senate.ReadCatalogueReportAsync(new SenateHearingReport(new Uri(proof.Cover)), token) :
                        await senate.ReadManualReportAsync(url.AbsolutePath, token);
                return (read.Asset, null);
            }
        }
        catch (Exception error) when (IncompleteRead(error, token))
        {
            ReportFailure(source, "revalidate", error);
            // Revalidate the official edition before publishing; incomplete reads can be retried.
        }
        return (null, null);
    }

    internal static async Task<string> ReplayArchivedSenateAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        // Historical Responses captures are validated by their original contract.
        // They are never resubmitted or converted into a new publication here.
        await using var db = await dataSource.OpenConnectionAsync(token);
        var archived = await db.QuerySingleOrDefaultAsync<(string Request, string Sha256)?>(new CommandDefinition("""
            SELECT q.request_key, b.document_sha256 FROM knowledge.enrichment_request q
            JOIN knowledge.document_analysis_binding b ON (b.kind, b.request_key, b.input_revision) = (q.kind, q.request_key, q.input_revision)
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id AND a.id::text = q.continuation
            WHERE q.kind = @SenateSource AND q.senate_analysis_capture IS NOT NULL AND b.withdrawn_at IS NULL
              AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
              AND (q.outcome IS NULL OR q.next_attempt_at <= statement_timestamp())
            ORDER BY q.next_attempt_at, q.request_key LIMIT 1
            """, new { SenateSource }, cancellationToken: token));
        if (archived is not { } item || await new EnrichmentQueue(dataSource).ClaimAsync(SenateSource, token, item.Request) is not { } claim)
            return "unchanged";
        var reading = await new SenateHearingAnalysisEnrichment(dataSource).ReadArchivedAsync(claim, item.Sha256, token);
        var outcome = reading is null ? "archive-unavailable" : reading.PendingDates > 0 ? "date-review-pending" : "review-pending";
        await using var tx = await db.BeginTransactionAsync(token);
        if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token))
            return "superseded";
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request SET outcome = @outcome, lease_token = NULL, lease_expires_at = NULL,
                next_attempt_at = CASE WHEN @pending THEN statement_timestamp() + interval '1 day' END
            WHERE (kind, request_key, input_revision, documentary_generation, lease_token) =
                (@Kind, @RequestKey, @InputRevision, @DocumentaryGeneration, @LeaseToken)
            """, new
        {
            outcome,
            pending = reading?.PendingDates > 0,
            claim.Kind,
            claim.RequestKey,
            claim.InputRevision,
            claim.DocumentaryGeneration,
            claim.LeaseToken
        }, tx, cancellationToken: token));
        await tx.CommitAsync(token);
        return outcome;
    }

    private async Task RefreshAuthorizedAsync(string source, IConfigurationSection[] grants, CancellationToken token)
    {
        var permitted = grants.Where(g => g["Id"] is not null && g["Sha256"] is not null &&
                GrantRight(source, g["Id"]!, g["Sha256"]!) is not null)
            .Select(g => (Id: g["Id"], Hash: g["Sha256"], Reference: g["Reference"], Destination: g["Destination"])).ToArray();
        if (permitted.Length == 0)
            return;
        await using var db = await dataSource.OpenConnectionAsync(token);
        var rows = await db.QueryAsync<(string Scope, DateTime? Deposit, string Url, string Cover, string Discovery)>(new CommandDefinition("""
            SELECT DISTINCT c.report_key, c.deposited_on::timestamp, d.url, c.cover_url, c.discovery
            FROM ingestion.hearing_report_capture c JOIN ingestion.document d ON d.id = c.document_id
            JOIN unnest(@ids, @hashes, @references, @destinations) authorized(id, sha, auth_ref, destination) ON d.sha256 = authorized.sha AND starts_with(authorized.id, d.url || '|')
            WHERE c.source = @source AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document WHERE id = d.id)
              AND NOT EXISTS (SELECT FROM ingestion.document reading
                  WHERE reading.source = c.source AND reading.analysis_input->>'HearingCatalogueDocumentId' = d.id::text
                    AND reading.analysis_input->>'HearingGrantId' = authorized.id
                    AND reading.analysis_input->>'Authorization' = authorized.auth_ref
                    AND reading.analysis_input->>'Destination' = authorized.destination)
            ORDER BY c.report_key LIMIT 5
            """, new
        {
            source,
            ids = permitted.Select(g => g.Id).ToArray(),
            hashes = permitted.Select(g => g.Hash).ToArray(),
            references = permitted.Select(g => g.Reference).ToArray(),
            destinations = permitted.Select(g => g.Destination).ToArray()
        },
            cancellationToken: token));
        foreach (var row in rows)
        {
            try
            {
                HearingAsset? asset;
                if (source == AssembleeSource && row.Deposit is { } deposit)
                {
                    var report = await assembly.ReadDepositedReportAsync(DateOnly.FromDateTime(deposit), row.Scope, token);
                    asset = report is null ? null : await assembly.ReadAssetAsync(report, token);
                }
                else if (source == SenateSource)
                {
                    var url = new Uri(row.Cover);
                    var edition = url.AbsolutePath.StartsWith("/compte-rendu-commissions/", StringComparison.Ordinal) ?
                        await senate.ReadCommissionMinutesAsync(url, token) :
                        await senate.ReadCatalogueReportAsync(new SenateHearingReport(url), token);
                    asset = edition.Asset;
                }
                else
                    asset = null;
                if (asset is not null)
                    await CaptureAsync(source, asset, row.Discovery, token);
            }
            catch (Exception error) when (IncompleteRead(error, token))
            {
                ReportFailure(source, "revalidate", error);
                // The verified edition remains available for an explicit relaunch.
            }
        }
    }

    private sealed record ReadingCapture(long DocumentId, string Sha256, string InputSha256, string Id, string GrantSha,
        string Authorization, string Destination, string? Annex, string Passages, string KnownBy,
        DateTime? PublishedOn, DateTime? ProviderUpdatedAt, string Title, string Producer, string License,
        string? Hearing, string? Page, string Locators, string Version, string Url, string Scope, string Cover,
        DateTime? DepositedOn, string CatalogueUrl)
    {
        public override string ToString() => nameof(ReadingCapture);
    }
}
