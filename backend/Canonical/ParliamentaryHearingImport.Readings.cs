using System.Globalization;
using System.Text.Json;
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
        var grants = configuration.GetSection(Reader(source).Adapter.Authorizations).GetChildren().ToArray();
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
        if (await HearingReadingRepository.WithdrawnAsync(db, tx, source, aliases, [asset.Scope], token))
            return false;

        if (await HearingReadingRepository.StoreCatalogueAsync(db, tx, source, asset, CatalogueVersion(asset), aliases, origin, token)
            is not { } catalogue)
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
            if (await HearingReadingRepository.WithdrawnAsync(db, tx, source, captureAliases, rowAliases, token))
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
                HearingCatalogueDocumentId = catalogue.DocumentId,
                DepositedOn = asset.DepositedOn,
                item.Hearing,
                item.ReportPage,
                HearingAnnex = item.Hearing is null && item.ReportPage is null ?
                    new HearingAnnexProof(asset.Scope, document.Url, asset.Cover, item.Locators, asset.DepositedOn) : null
            }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var approval = await HearingReadingRepository.StoreReadingAsync(db, tx, source, captureDoc, captureAliases, input, token);
            if (approval is not null)
                await DocumentAdmission.ScheduleAsync(db, tx, approval, token);
        }
        await tx.CommitAsync(token);
        return catalogue.Changed;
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
        var reader = Reader(source);
        var reading = await reader.PrepareReadingAsync(asset, edition, grant, selected, token);
        if (reading is null || reading.Hearing is not null && reader.Adapter.Proof.Minutes is null ||
            reading.Page is not null && reader.Adapter.Proof.Report is null ||
            reading.Hearing is not null && reading.Page is not null)
            return null;
        if (reading is { Hearing: null, Page: null })
        {
            var annex = new HearingAnnexProof(asset.Scope, document.Url, asset.Cover, locators, asset.DepositedOn);
            if (annex.Verify(reader.Adapter.Proof, asset, passages) is null)
                return null;
        }
        return new(grant, document.Sha256, right, passages, locators, reading.Document, reading.Hearing, reading.Page);
    }

    internal static DocumentBatchSource BatchSource(IConfiguration configuration, HearingSource adapter) =>
        new(adapter.Source, configuration, (db, ids, token) => BatchDocument.AllowedAsync(db, adapter.Source, ids, doc =>
        {
            var input = JsonElement.Parse(doc.Input);
            return input.TryGetProperty("HearingGrantId", out var id) && id.GetString() is { } grant &&
                input.TryGetProperty("HearingGrantSha256", out var sha) && sha.GetString() is { } hash &&
                doc.Permits(GrantRight(configuration, adapter, grant, hash));
        }, token));

    private DocumentTransfer? GrantRight(string source, string id, string hash) =>
        GrantRight(configuration, Reader(source).Adapter, id, hash);

    private static DocumentTransfer? GrantRight(IConfiguration configuration, HearingSource adapter, string id, string hash)
    {
        if (ReviewedSplit(configuration, adapter, id, hash) is { } split &&
            (!adapter.Proof.AcceptsReviewedSplit || HearingSplitApproval.Parse(split) is not { } approval ||
                id.Split('|') is not [_, var locators] || !locators.Split(',').Contains(approval.Locator, StringComparer.Ordinal)))
            return null;
        return DocumentTransfer.Find(configuration, adapter.Authorizations, id, hash, publication: true,
            extraFields: ["PublishFields", "ReviewedSplit"]);
    }

    private bool Permitted(string source, string id, string hash, DocumentTransfer right) => GrantRight(source, id, hash) == right;

    private string? PublicationFields(string source, string id, string hash) =>
        configuration.GetSection(Reader(source).Adapter.Authorizations).GetChildren().Where(g => g["Id"] == id && g["Sha256"] == hash)
            .Take(2).ToArray() is [var grant] ? grant["PublishFields"] : null;

    private string? ReviewedSplit(string source, string id, string hash) =>
        ReviewedSplit(configuration, Reader(source).Adapter, id, hash);

    private static string? ReviewedSplit(IConfiguration configuration, HearingSource adapter, string id, string hash) =>
        configuration.GetSection(adapter.Authorizations).GetChildren().Where(g => g["Id"] == id && g["Sha256"] == hash)
            .Take(2).ToArray() is [var grant] ? grant["ReviewedSplit"] : null;

    public async Task<string> EnrichAsync(string kind, CancellationToken token)
    {
        if (readers.SingleOrDefault(reader => reader.Adapter.SearchKind == kind) is { } searchReader)
            return await SearchAsync(searchReader, token);
        var reader = Reader(kind);
        var source = reader.Adapter.Source;
        await using var db = await dataSource.OpenConnectionAsync(token);
        var grants = configuration.GetSection(Reader(source).Adapter.Authorizations).GetChildren()
            .Where(grant => grant["Id"] is { } id && grant["Sha256"] is { } hash &&
                GrantRight(source, id, hash) is not null)
            .ToArray();
        await RefreshAuthorizedAsync(source, grants, token);
        // Re-evaluate only this authorized edition when the admission rules,
        // the reviewed fields or the approved split change.
        foreach (var grant in grants.Where(g => HearingRelease.ValidFields(g["PublishFields"]) &&
                     bool.TryParse(g["MayPublish"], out var mayPublish) && mayPublish))
            await RecheckReleaseAsync(db, source, grant, token);

        var pending = (await DocumentAdmission.DueAsync(db, source, "HearingGrantId", "HearingGrantSha256", grants, token,
            oldestFirst: true)).Take(20).ToArray();
        var processed = 0;
        var admitted = false;
        foreach (var (id, _, _) in pending)
        {
            var row = await HearingReadingRepository.FindReadingAsync(db, source, id, token);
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
            var (outcome, request) = await extraction.ForTransfer(right.Online).ReadAsync(approval, Allowed, token, requireCurrentEdition: false);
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
        if (pending.Length > 0)
            await DocumentAdmission.RotateDueAsync(db, pending.Select(item => item.Id).ToArray(), token);
        if (admitted)
            return "accepted";
        if (processed > 0)
            return "review-pending";
        return await reader.ReplayArchivedAsync(token);
    }

    private static Task RecheckReleaseAsync(NpgsqlConnection db, string source, IConfigurationSection grant,
        CancellationToken token)
    {
        var fields = grant["PublishFields"];
        var fingerprint = DocumentExtraction.Digest(JsonSerializer.Serialize(new { version = 2, fields, split = grant["ReviewedSplit"] }));
        return HearingReadingRepository.RecheckReleaseAsync(db, source, grant["Id"], grant["Sha256"], grant["Reference"],
            grant["Destination"], fields, fingerprint, token);
    }

    private async Task<bool> AdmitHearingAsync(NpgsqlConnection db, string source, HearingReadingCapture row, DocumentApproval approval,
        string request, DocumentTransfer right, string fields, CancellationToken token)
    {
        var annex = row.Annex is null ? null : JsonSerializer.Deserialize<HearingAnnexProof>(row.Annex);
        var hearing = row.Hearing is null ? null : JsonSerializer.Deserialize<HearingReference>(row.Hearing);
        var page = row.Page is null ? null : JsonSerializer.Deserialize<ReportPage>(row.Page);
        var locators = JsonSerializer.Deserialize<string[]>(row.Locators)!;
        var proof = annex ?? new HearingAnnexProof(row.Scope, row.CatalogueUrl, row.Cover, locators,
            row.DepositedOn is { } deposit ? DateOnly.FromDateTime(deposit) : null);
        var split = ReviewedSplit(source, row.Id, row.GrantSha);
        if (split is not null && (!Reader(source).Adapter.Proof.AcceptsReviewedSplit || annex is null || HearingSplitApproval.Parse(split) is not { } splitApproval ||
                !annex.Locators.Contains(splitApproval.Locator, StringComparer.Ordinal)))
            return false;
        bool Allowed() => Permitted(source, row.Id, row.GrantSha, right) &&
            PublicationFields(source, row.Id, row.GrantSha) == fields && ReviewedSplit(source, row.Id, row.GrantSha) == split;
        var answer = await HearingReadingRepository.FindFactsAsync(db, approval.DocumentId, request, token);
        if (answer.Facts is null || !Allowed())
            return false;
        var facts = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, JsonSerializerOptions.Web)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw)!;
        var passages = JsonSerializer.Deserialize<string[]>(row.Passages)!;
        var verification = await extraction.ForTransfer(right.Online).VerifyAsync(approval, HearingAdmission.Question(facts, raw),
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
        var release = new HearingRelease(Reader(source).Adapter, row.Id, row.GrantSha, right, fields, edition, annex, passages, Allowed, split, pdf);
        if (!release.Matches(annex, hearing, page, row.Version, row.Url, approval.Sha256, passages, locators,
            row.Id, row.GrantSha, row.Authorization, row.Destination,
            row.PublishedOn, row.ProviderUpdatedAt, row.Title, row.Producer, row.License))
        {
            await DocumentAdmission.FinishAsync(db, null, [row.DocumentId], "evidence-pending", token);
            return false;
        }
        var publications = HearingAdmission.Publications(answer.Attempt, fingerprint, review, facts, raw, verification.Witnesses,
            proof, passages, DateOnly.ParseExact(row.KnownBy, "yyyy-MM-dd", CultureInfo.InvariantCulture), fields, split, release.Edition, hearing, page, release.Proof);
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
            var evidence = await Reader(source).ReadEvidenceAsync(new(proof.Scope, proof.Url, proof.Cover, proof.DepositedOn),
                hearing, page, token);
            return (evidence.Edition, evidence.Pdf);
        }
        catch (Exception error) when (IncompleteRead(error, token))
        {
            ReportFailure(source, "revalidate", error);
            // Revalidate the official edition before publishing; incomplete reads can be retried.
        }
        return (null, null);
    }

    private async Task RefreshAuthorizedAsync(string source, IConfigurationSection[] grants, CancellationToken token)
    {
        var permitted = grants.Where(g => g["Id"] is not null && g["Sha256"] is not null &&
                GrantRight(source, g["Id"]!, g["Sha256"]!) is not null)
            .Select(g => (Id: g["Id"], Hash: g["Sha256"], Reference: g["Reference"], Destination: g["Destination"])).ToArray();
        if (permitted.Length == 0)
            return;
        await using var db = await dataSource.OpenConnectionAsync(token);
        var rows = await HearingReadingRepository.RefreshCandidatesAsync(db, source, permitted, token);
        foreach (var row in rows)
        {
            try
            {
                var reference = new HearingEditionReference(row.Scope, row.Url, row.Cover,
                    row.Deposit is { } deposit ? DateOnly.FromDateTime(deposit) : null);
                var asset = await Reader(source).RefreshAsync(reference, token);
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
}
