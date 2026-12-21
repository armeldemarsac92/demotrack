using System.Globalization;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Canonical.Messaging;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyNotices;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal sealed record NoticeReading(BiographyReadingDocument Document, BiographyNoticeInput Input, BiographyFact[] Facts)
{
    internal long DocumentId => Document.Id;
    internal string Sha256 => Document.Sha256;
    internal DocumentApproval Approval => new(DocumentId, Sha256, Document.InputSha256);
}

internal sealed class BiographyReading(NpgsqlDataSource database, IConfiguration configuration, ReadingAdapter adapter,
    DocumentExtraction extraction, IHttpClientFactory? clients, TimeProvider? clock)
{
    private static readonly JsonSerializerOptions Fields = JsonSerializerOptions.Web;

    internal async Task<SnapshotResult?> ResumeAsync(CancellationToken token)
    {
        var source = adapter.Source;
        var today = ParisDay((clock ?? TimeProvider.System).GetUtcNow());
        await using var db = await database.OpenConnectionAsync(token);
        var current = await BiographyCaptureRepository.ReadCaptureAsync(db, null, source, token);
        if (current is null)
            return null;

        var work = await BiographyReadingQueue.ReadAsync(db, null, configuration, adapter.Publication, token);
        var recovery = await BiographyCorrectionRecovery.ResumeAsync(db, configuration, adapter.Publication, work, today, token);
        if (recovery is not null)
            return recovery;
        foreach (var group in work.Where(m => m.Deferred).GroupBy(m => m.Fingerprint))
        {
            var first = group.First();
            var archive = new BiographyCaptureState
            {
                CapturedAt = first.CapturedAt,
                Fingerprint = first.Fingerprint,
                Members = group.Select(m => m.Id).ToArray(),
                Ready = true,
                Received = first.Received ?? group.Count()
            };
            var result = await ResumeEditionAsync(db, today, archive, work, true, token);
            if (result?.Outcome is "accepted" or "superseded")
                return result;
            // A completed deferred reading can retire its queue entry without publishing a new revision.
            if (result?.Outcome == "unchanged")
                work = await BiographyReadingQueue.ReadAsync(db, null, configuration, adapter.Publication, token);
        }
        return current.NeedsReading(today)
            ? await ResumeEditionAsync(db, today, current, work, false, token)
            : null;
    }

    private async Task<SnapshotResult?> ResumeEditionAsync(NpgsqlConnection db, DateOnly today,
        BiographyCaptureState current, BiographyReadingQueue.Member[] work, bool historical, CancellationToken token)
    {
        var source = adapter.Source;
        var coverage = new PositionReviewCoverage();
        coverage.AwaitReading(work.Where(m => m.Fingerprint != current.Fingerprint).Select(m => m.BiographyId));
        var readings = await BiographyCaptureRepository.ReadMembersAsync(db, source, current.Members, token);
        var resolved = new List<NoticeReading>();
        foreach (var notice in readings)
        {
            var input = JsonSerializer.Deserialize<BiographyNoticeInput>(notice.Input)!;
            bool Allowed()
            {
                if (!BiographyCapture.Permitted(configuration, source, input))
                    return false;
                using var connection = database.OpenConnection();
                return BiographyCaptureRepository.IsReadingMember(connection, source, current.Fingerprint, notice.Id);
            }
            if (input.Sha256 != notice.Sha256 || input.ArchiveSha256 != current.Fingerprint || !Allowed())
                continue;
            var reader = extraction.ForTransfer(BiographyCapture.Permitted(configuration, source, input, upload: true));
            var facts = await PositionAdmission.ReadIndependentAsync(
                () => ReadNoticeAsync(db, adapter, reader, notice, input, Allowed, token), token);
            if (facts is not null)
                resolved.Add(new(notice, input, facts));
        }

        var comparisons = new List<BiographyPositionChanges>();
        if (adapter.Publication.Anchor == BiographyEpisodeAnchor.CareerEntry)
            foreach (var notice in resolved)
                if (await BiographyPositionChanges.CompareAsync(database, db, configuration, source, notice, extraction,
                        !coverage.CanCompare(notice.Input.BiographyId), token) is { } changes)
                    comparisons.Add(changes);

        // Include generated amendments in the same corroboration pass, before
        // taking the source lock. One document and exact role need one lookup.
        var extracted = resolved.SelectMany(n => n.Facts).ToArray();
        var candidates = extracted.Concat(comparisons.SelectMany(c => c.Replacements(adapter)))
            .DistinctBy(f => (f.DocumentId, f.RoleKey)).ToArray();
        if (adapter.Corroborate is { } corroborate && clients is not null && clock is not null && candidates.Length > 0)
            candidates = await corroborate(candidates, clients, clock, token);
        var corroborated = candidates.ToDictionary(f => (f.DocumentId, f.RoleKey));

        await using var tx = await db.BeginTransactionAsync(token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var outstanding = await BiographyReadingQueue.ReadAsync(db, tx, configuration, adapter.Publication, token);
        if (!work.SequenceEqual(outstanding))
            return new(null, revision, "superseded", 0);
        if (!historical)
        {
            var latest = await BiographyCaptureRepository.ReadCaptureAsync(db, tx, source, token);
            if (latest?.Fingerprint != current.Fingerprint || !latest.Members.SequenceEqual(current.Members) || !latest.NeedsReading(today))
                return new(null, revision, "superseded", 0);
        }

        // The authorization and both answers of each notice are independent. Recheck them
        // under the source lock, which also guards withdrawals and edition replacement.
        var permitted = await BiographyCapture.AllowedAsync(db, configuration, source, resolved.Select(n => n.DocumentId).ToArray(), token, tx);
        foreach (var notice in resolved)
            if (permitted.Contains(notice.DocumentId) && notice.Facts.Length != 0 &&
                !await PositionRelationRepository.AnswersAvailableAsync(db, tx, notice.DocumentId, notice.Facts[0].ReadingAttempt,
                    notice.Facts[0].ReviewAttempt, token))
                permitted.Remove(notice.DocumentId);
        var withdrawn = await BiographyCaptureRepository.WithdrawnMembersAsync(db, tx, source, current.Members, token);
        permitted.ExceptWith(withdrawn);
        var pending = current.Members.Except(permitted).Except(withdrawn).ToHashSet();
        if (permitted.Count == 0 && withdrawn.Length == 0 && pending.Count != 0)
            return null;

        pending.UnionWith(resolved.Where(n => n.Facts.Length == 0 && !coverage.CanCompare(n.Input.BiographyId))
            .Select(n => n.DocumentId));
        var factsToPublish = extracted.Where(f => permitted.Contains(f.DocumentId))
            .Select(f => corroborated[(f.DocumentId, f.RoleKey)]).ToList();
        var correctionFingerprint = BiographyCapture.CorrectionFingerprint(configuration, source);
        var corrections = resolved.Where(n => permitted.Contains(n.DocumentId))
            .SelectMany(n => PositionCorrections.Read(configuration, source, n.Sha256)
                .Select(c => new BiographyCorrection(n.DocumentId, n.Sha256, c))).ToList();
        foreach (var comparison in comparisons.Where(c => permitted.Contains(c.Notice.DocumentId)))
            if (await comparison.ApplyAsync(db, tx, configuration, adapter, factsToPublish, corrections, corroborated, token))
                pending.Add(comparison.Notice.DocumentId);
        // A held amendment does not constitute a new edition of every other
        // exercise. In particular two stalled archives must not alternate.
        var result = (historical || pending.Count != 0 && current.Gone.Length == 0) && factsToPublish.Count == 0 && corrections.Count == 0
            ? new SnapshotResult(null, revision, "unchanged", 0)
            : await BiographyPublication.PublishAsync(db, tx, adapter.Publication, current.Fingerprint, current.Received, factsToPublish,
                current.Gone, new DateTimeOffset(current.CapturedAt, TimeSpan.Zero), today, token, corrections.ToArray(), correctionFingerprint);
        if (result.Outcome is "accepted" or "unchanged")
        {
            if (historical)
                await BiographyReadingQueue.CompleteAsync(db, tx, current.Members.Except(pending).ToArray(), token);
            else
            {
                var evidence = await PositionRelationRepository.PublicationFingerprintAsync(db, tx, current.Members, correctionFingerprint, token);
                await BiographyCaptureRepository.FinishPublicationAsync(db, tx, source, result.BatchId, pending.Count == 0, evidence, token);
            }
            var receipt = result.BatchId is { } batch ? ObservationBatchAccepted.Create(batch, source, result.Revision).EventId : (Guid?)null;
            var admitted = factsToPublish.Select(f => f.DocumentId).Distinct().ToArray();
            await DocumentAdmission.FinishAsync(db, tx, admitted, "admitted", token, receipt, pending.ToArray());
            await DocumentAdmission.FinishAsync(db, tx, permitted.Except(admitted).ToArray(), "unverified", token, pending: pending.ToArray());
            await DocumentAdmission.FinishAsync(db, tx, withdrawn, "withdrawn", token);
            await tx.CommitAsync(token);
        }
        return result;
    }

    private static async Task<BiographyFact[]?> ReadNoticeAsync(NpgsqlConnection db, ReadingAdapter adapter, DocumentExtraction extraction,
        BiographyReadingDocument notice, BiographyNoticeInput input, Func<bool> allowed, CancellationToken token)
    {
        var approval = new DocumentApproval(notice.Id, notice.Sha256, notice.InputSha256);
        var (outcome, request) = await extraction.ReadAsync(approval, allowed, token, requireCurrentEdition: false);
        if (outcome == "no-anchored-fact" && adapter.Contract.Accepts([]))
            return [];
        if (outcome != "normalized" || request is null)
            return null;
        var answer = await BiographyCaptureRepository.ReadAnswerAsync(db, approval, request, token);
        if (answer is null)
            return null;
        var normalized = JsonSerializer.Deserialize<NormalizedFact[]>(answer.Facts, Fields)!;
        var raw = JsonSerializer.Deserialize<RawFact[]>(answer.Raw)!;
        var proposals = BiographyPositionVerification.Proposals(input, normalized, raw, adapter.Contract);
        if (proposals.Length == 0)
            return adapter.Contract.Accepts([]) ? [] : null;
        var question = JsonSerializer.Serialize(proposals.Select(p => new { n = p.Index, fonction = p.Title, citations = p.Citations }), Fields);
        var verification = await extraction.VerifyAsync(approval, question, PositionReviewKind.Document, allowed, token);
        if (verification.Outcome == "no-anchored-fact" && adapter.Contract.Accepts([]))
            return [];
        if (verification is not { Outcome: "verified", Attempt: { } review } || !allowed())
            return null;
        var verified = BiographyPositionVerification.Verify(input, proposals, verification.Witnesses);
        if (!adapter.Contract.Accepts(verified))
            return null;
        return verified.Select(role => ReadFact(notice, input, role.Proposal.Holder, role.Proposal.Title, role.Proposal.Organization,
            role.Start, role.End, role.Citations, approval, answer.AttemptId, review, adapter)).ToArray();
    }

    internal static BiographyFact ReadFact(BiographyReadingDocument notice, BiographyNoticeInput input, string name, string title,
        string employer, string? start, string? end, RawCitation[] citations, DocumentApproval approval, Guid attempt, Guid review, ReadingAdapter adapter)
    {
        var holder = name.Split(' ', 2);
        var person = NoticePersonKey(input.BiographyId);
        var organization = "biographies:org:" + input.BiographyId + ":" + Digest(ObservationNames.Normalize(employer))[..24];
        var key = "biographies:position:" + input.BiographyId + ":" + Digest(new
        {
            Title = title,
            Organization = employer,
            Start = start,
            End = end
        })[..32];
        var cited = citations.Select(c => c.Passage).Distinct().Order().ToArray();
        var locator = input.Section + ", " + string.Join(", ", cited.Where(i => i > 1).Select(i =>
            adapter.PassageLabel + input.Numbers[i - 1]));
        return new BiographyFact
        {
            PersonKey = person,
            OrganizationKey = organization,
            RoleKey = key,
            GivenName = holder[0],
            FamilyName = holder[1],
            Title = title,
            Organization = employer,
            Kind = "documented_position",
            Sector = "unknown",
            Start = start,
            End = end,
            Observed = input.UpdatedAt ?? notice.Publication?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Published = notice.Publication?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Locator = locator,
            PersonLocator = "Titre de la notice",
            OrganizationLocator = locator,
            Url = notice.Url,
            Sha256 = notice.Sha256,
            DocumentId = notice.Id,
            DocumentAliases = input.Aliases.Where(a => a.StartsWith("document:", StringComparison.Ordinal)).Select(a => a[9..]).ToArray(),
            RoleAliases = adapter.RoleAliases(input.BiographyId),
            Capture = new CapturedStatement(approval, input.Aliases, cited.Select(i => new RawCitation(i, input.Passages[i - 1])).ToArray()),
            ReadingAttempt = attempt,
            ReviewAttempt = review,
            ApprovedPassages = cited
        };
    }

}
