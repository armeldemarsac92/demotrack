using System.Globalization;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;
using static Demotrack.Canonical.BiographyNotices;
using static Demotrack.Canonical.BiographyValues;

namespace Demotrack.Canonical;

internal sealed record BiographyCaptureNotice(string Id, SourceDocument Document, string? UpdatedAt, string? Subject, string Section,
    string[] Passages, int[] Numbers);

internal sealed record BiographyNoticeInput(string BiographyId, string Sha256, string? Subject, string Section, int[] Numbers,
    string? UpdatedAt, string[] Passages, string Authorization, string Destination, DocumentNotice Notice, string[] Aliases,
    string ArchiveSha256)
{
    public string Contract => "document-v1";
    public bool RequiresPermission => true;
    public object[] Groups => [];
}

internal static class BiographyCapture
{
    internal const string Authorizations = "Canonical:BiographyReading:Authorizations";

    private sealed record NoticeGrant(DocumentTransfer Right, int[] Passages);

    private static NoticeGrant? Grant(IConfiguration configuration, string source, string id, string sha256)
    {
        var key = source + ":" + id;
        var right = DocumentTransfer.Find(configuration, Authorizations, key, sha256, publication: true, extraFields: ["Passages"]);
        if (right is null)
            return null;
        var entry = configuration.GetSection(Authorizations).GetChildren().SingleOrDefault(g => g["Id"] == key && g["Sha256"] == sha256);
        var passages = entry?.GetSection("Passages").GetChildren()
            .Select(p => int.TryParse(p.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0).ToArray();
        if (passages is not { Length: > 0 } || passages.Any(n => n <= 0) || passages.Distinct().Count() != passages.Length)
            return null;
        return new NoticeGrant(right, passages.Order().ToArray());
    }

    private static NoticeGrant? EligibleGrant(IConfiguration configuration, string source, BiographyCaptureNotice notice) =>
        notice.Passages.Length == notice.Numbers.Length && notice.Passages.Length >= 2 &&
        notice.Numbers[0] == 0 && notice.Numbers.Skip(1).All(n => n > 0) &&
        notice.Numbers.Distinct().Count() == notice.Numbers.Length && !notice.Passages.Any(string.IsNullOrWhiteSpace) &&
        Grant(configuration, source, notice.Id, notice.Document.Sha256) is { Right.MayPublish: true } grant &&
        grant.Passages.All(notice.Numbers.Contains) ? grant : null;

    internal static async Task<SnapshotResult> StageAsync(NpgsqlDataSource database, IConfiguration configuration,
        ReadingAdapter adapter, BiographyCaptureNotice[] notices, string[] gone, int received, string indexHash, DateTimeOffset collectedAt, CancellationToken token)
    {
        var source = adapter.Source;
        if (notices.Select(n => n.Id).Distinct(StringComparer.Ordinal).Count() != notices.Length)
            throw new InvalidDataException("Une collection de notices contient des identifiants ambigus.");
        await using var db = await database.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, source, token);
        var previous = await BiographyCaptureRepository.ReadCaptureAsync(db, tx, source, token);
        if (previous is not null && previous.CapturedAt > collectedAt.UtcDateTime)
            return new(null, revision, "superseded", 0);
        var selected = notices.Select(n => (Notice: n, Grant: EligibleGrant(configuration, source, n))).ToArray();
        var fingerprint = Digest(new
        {
            indexHash,
            gone,
            received,
            Notices = selected.Select(n => new
            {
                n.Notice.Id,
                n.Notice.Document.Url,
                n.Notice.Document.Sha256,
                n.Notice.UpdatedAt,
                Reference = n.Grant?.Right.Reference,
                Destination = n.Grant?.Right.Destination,
                MayPublish = n.Grant?.Right.MayPublish,
                Passages = n.Grant?.Passages
            }).OrderBy(n => n.Id, StringComparer.Ordinal)
        });
        if (previous is { Completed: true } && previous.Fingerprint == fingerprint &&
            (previous.NextPublication is null || previous.NextPublication > ParisDay(collectedAt).ToDateTime(TimeOnly.MinValue)))
        {
            // A cited correction may arrive after the reading. Reuse its exact
            // approved inputs, including the archive hash and withdrawal keys.
            var corrections = CorrectionFingerprint(configuration, source);
            var evidence = await PositionRelationRepository.PublicationFingerprintAsync(db, tx, previous.Members, corrections, token);
            if ((previous.CorrectionFingerprint ?? Digest(Array.Empty<string>())) != evidence ||
                await new PositionHistoryRepository(db, tx, token).HasChangedCorrectionEvidenceAsync(previous.Members, corrections))
            {
                await BiographyCaptureRepository.StageCaptureAsync(db, tx, source, collectedAt, fingerprint, previous.Members,
                    gone, received, previous.Ready, token);
                await tx.CommitAsync(token);
                return new(null, revision, "analysis-queued", 0);
            }
            await BiographyCaptureRepository.RefreshCaptureTimeAsync(db, tx, source, collectedAt, token);
            await tx.CommitAsync(token);
            return new(null, revision, "unchanged", 0);
        }

        // An older URL belongs to the stable provider ID, even after a permalink changes.
        var history = await BiographyCaptureRepository.ReadHistoryAsync(db, tx, source, notices.Select(n => n.Id).ToArray(), token);
        var additionalAliases = adapter.ReserveAliases is { } reserve
            ? await reserve(db, tx, notices, history, token)
            : new Dictionary<string, string[]>();
        if (additionalAliases is null)
            return new(null, revision, "preserved-current-edition", 0);

        // A 410 is positive withdrawal evidence, while an omitted index entry is not.
        await BiographyCaptureRepository.WithdrawGoneAsync(db, tx, source, gone, token);
        var withdrawn = await BiographyCaptureRepository.ReadWithdrawalsAsync(db, tx, source, token);
        var capturedAliases = notices.ToDictionary(notice => notice.Id, notice => new NoticeAliases(
            new[] { notice.Id, notice.Document.Id, notice.Document.ExternalId, notice.Document.Url, notice.Document.Sha256,
                source + ":collection", adapter.Publication.CollectionUrl, NoticeDocumentKey(source, notice.Id, notice.Document) }
                .Concat(history[notice.Id].SelectMany(item => new[] { item.Url, item.Key }))
                .Concat(additionalAliases.GetValueOrDefault(notice.Id) ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            [NoticePersonKey(notice.Id), .. adapter.RoleAliases(notice.Id)]), StringComparer.Ordinal);
        var active = selected.Where(n => !capturedAliases[n.Notice.Id].Documents.Any(key => withdrawn.Contains(("document", key))) &&
            !capturedAliases[n.Notice.Id].Observations.Any(key => withdrawn.Contains(("observation", key)))).ToArray();
        var members = new List<long>();
        foreach (var (notice, grant) in active)
        {
            if (grant is null)
                continue;
            var aliases = capturedAliases[notice.Id];
            var selectedPassages = notice.Numbers.Select((number, index) => (number, index))
                .Where(p => p.number == 0 || grant.Passages.Contains(p.number)).ToArray();
            var input = new BiographyNoticeInput(notice.Id, notice.Document.Sha256, notice.Subject, notice.Section,
                selectedPassages.Select(p => p.number).ToArray(), notice.UpdatedAt,
                selectedPassages.Select(p => notice.Passages[p.index]).ToArray(), grant.Right.Reference, grant.Right.Destination,
                new DocumentNotice(notice.Document.Producer, notice.Document.License),
                aliases.Documents.Select(x => "document:" + x).Concat(aliases.Observations.Select(x => "observation:" + x)).ToArray(), fingerprint);
            var version = "biography-reading:" + Digest(input);
            if (!Permitted(configuration, source, input))
                continue;
            var id = await BiographyCaptureRepository.InsertDocumentAsync(db, tx, source, NoticeDocumentKey(source, notice.Id, notice.Document), notice.Document, version,
                aliases.Documents.Concat(input.Aliases.Where(a => a.StartsWith("observation:", StringComparison.Ordinal))).ToArray(),
                JsonSerializer.Serialize(input), token);
            var approval = await BiographyCaptureRepository.ReadApprovalAsync(db, tx, id, token);
            // A withdrawn notice is omitted with its existing revocation intact.
            if (approval is null)
                continue;
            await DocumentAdmission.ScheduleAsync(db, tx, approval, token);
            members.Add(id);
        }
        // Missing grants are revisited on the next collection, without storing their passages.
        var ready = members.Count > 0 || active.Length == 0;
        if (previous is not null && adapter.Publication.Anchor == BiographyEpisodeAnchor.CareerEntry)
            await BiographyReadingQueue.PreserveAsync(db, tx, source, members.ToArray(), token);
        await BiographyCaptureRepository.StageCaptureAsync(db, tx, source, collectedAt, fingerprint, members.ToArray(), gone, received, ready, token);
        await tx.CommitAsync(token);
        return new(null, revision, ready ? "analysis-queued" : "transfer-pending", 0);
    }

    internal static string CorrectionFingerprint(IConfiguration configuration, string source) =>
        Digest(PositionCorrections.Read(configuration, source).Select(c => JsonSerializer.Serialize(c)).Order(StringComparer.Ordinal));

    internal static async Task<HashSet<long>> AllowedAsync(NpgsqlConnection db, IConfiguration configuration, string source, long[] ids,
        CancellationToken token, NpgsqlTransaction? tx = null, bool upload = false)
    {
        var captures = await BiographyCaptureRepository.ReadAllowedInputsAsync(db, tx, source, ids, token);
        return captures.Where(c => Permitted(configuration, source, JsonSerializer.Deserialize<BiographyNoticeInput>(c.Json)!, upload))
            .Select(c => c.Id).ToHashSet();
    }

    internal static bool Permitted(IConfiguration configuration, string source, BiographyNoticeInput input, bool upload = false) =>
        Grant(configuration, source, input.BiographyId, input.Sha256) is { Right.MayPublish: true } grant &&
        (!upload || grant.Right.Online) && grant.Right.Reference == input.Authorization && grant.Right.Destination == input.Destination &&
        grant.Passages.SequenceEqual(input.Numbers.Skip(1).Order());

    private sealed record NoticeAliases(string[] Documents, string[] Observations);
}
