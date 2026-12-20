using System.Text;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial class ParliamentaryHearingImport
{
    private async Task<string> SearchAsync(HearingReader reader, CancellationToken token)
    {
        var kind = reader.Adapter.SearchKind;
        var source = reader.Adapter.Source;
        var enabled = SearchEnabled(kind);
        if (!configuration.GetValue<bool>(enabled))
            return "permission-pending";
        await using var db = await dataSource.OpenConnectionAsync(token);
        if (await ParliamentaryHearingSearchRepository.ClaimAsync(db, dataSource, kind, token) is not { } repository)
            return "unchanged";

        if (await repository.CurrentAsync(token) is not { } lead || !configuration.GetValue<bool>(enabled))
            return await FinishAsync("lead-unavailable", null, clear: true);

        var signature = DocumentExtraction.Digest(JsonSerializer.Serialize(new[] { lead.GivenName, lead.FamilyName }));
        var initial = new HearingSearchProgress
        {
            ThroughOn = CivilDate(clock.GetUtcNow()).ToDateTime(TimeOnly.MinValue),
            Stage = reader.InitialCursor.Stage,
            Page = reader.InitialCursor.Page,
            Offset = reader.InitialCursor.Offset
        };
        if (await StartAsync() is not { } progress)
            return await FinishAsync("lead-unavailable", null, clear: true);
        initial = initial with { ThroughOn = progress.ThroughOn };
        var query = new HearingSearchQuery(lead.GivenName, lead.FamilyName, DateOnly.FromDateTime(lead.AfterOn),
            DateOnly.FromDateTime(progress.ThroughOn));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var cancellation = timeout.Token;
        try
        {
            for (var index = 0; index < reader.PagesPerAttempt; index++)
            {
                if (!await StillEligibleAsync(cancellation))
                    return await FinishAsync("lead-unavailable", null, clear: true);
                var assets = new List<HearingAsset>();
                var page = await reader.SearchAsync(query, new(progress.Stage, progress.Page, progress.Offset), cancellation);
                if (page.Incomplete)
                    break;
                var total = page.Pagination?.Total ?? progress.ExpectedTotal;
                var seen = progress.ResultIds.Concat(page.Pagination?.ResultIds ?? []).ToArray();
                var stageContinues = page.Next?.Stage == progress.Stage;
                if (progress.ExpectedTotal is not null && total != progress.ExpectedTotal ||
                    seen.Any(string.IsNullOrWhiteSpace) || seen.Distinct(StringComparer.Ordinal).Count() != seen.Length ||
                    total is { } expected && (seen.Length > expected || !stageContinues && seen.Length != expected))
                    return await RestartAsync();
                var next = page.Next is { } cursor ? progress with
                {
                    Stage = cursor.Stage,
                    Page = cursor.Page,
                    Offset = cursor.Offset,
                    ExpectedTotal = stageContinues ? total : null,
                    ResultIds = stageContinues ? seen : []
                } : null;
                foreach (var report in page.Reports)
                {
                    if (!await StillEligibleAsync(cancellation))
                        return await FinishAsync("lead-unavailable", null, clear: true);
                    var asset = await report.Read(cancellation) ?? throw new InvalidDataException("L’édition d’audition recherchée est indisponible.");
                    if (!await StillEligibleAsync(cancellation))
                        return await FinishAsync("lead-unavailable", null, clear: true);
                    await CaptureAsync(source, asset, "documentary_search", cancellation);
                    assets.Add(asset);
                }
                if (await CheckpointAsync(next, assets) is { } outcome)
                    return outcome;
            }
        }
        catch (Exception error) when (IncompleteRead(error, token))
        {
            ReportFailure(kind, "search", error);
        }
        return await FinishAsync("incomplete-search", clock.GetUtcNow().AddDays(1));

        async Task<bool> StillEligibleAsync(CancellationToken ct, NpgsqlTransaction? tx = null) =>
            configuration.GetValue<bool>(enabled) && lead == await repository.CurrentAsync(ct, tx);

        async Task<HearingSearchProgress?> StartAsync()
        {
            await using var tx = await db.BeginTransactionAsync(token);
            if (!await repository.LockCurrentAsync(tx, token) || !await StillEligibleAsync(token, tx))
                return null;
            var saved = await repository.LoadAsync(signature, lead.AfterOn, tx, token);
            if (saved is null)
                await repository.SaveAsync(initial, signature, lead.AfterOn, tx, token);
            if (!await repository.LockCurrentAsync(tx, token) || !await StillEligibleAsync(token, tx))
                return null;
            await tx.CommitAsync(token);
            return saved ?? initial;
        }

        async Task<string?> CheckpointAsync(HearingSearchProgress? next, IReadOnlyList<HearingAsset> assets)
        {
            await using var tx = await db.BeginTransactionAsync(cancellation);
            await repository.LockSourceAsync(tx, source, cancellation);
            if (!await repository.LockCurrentAsync(tx, cancellation))
                return "superseded";
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);

            var mentions = progress.MentionDocumentIds.ToHashSet();
            foreach (var asset in assets)
            {
                var current = await repository.CurrentCaptureAsync(tx, source, asset, CatalogueVersion(asset), cancellation);
                if (current.Withdrawn)
                    continue;
                // A false CaptureAsync result can also be an unchanged edition. If the
                // edition read here is no longer current, the page has not been verified.
                if (current.DocumentId is not { } id)
                    return await FinishInTransactionAsync("incomplete-search", clock.GetUtcNow().AddDays(1), tx);
                if (MentionsApplicant(asset, lead.GivenName, lead.FamilyName))
                    mentions.Add(id);
            }
            if (!await repository.LockCurrentAsync(tx, cancellation))
                return "superseded";
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);
            if (next is not null)
            {
                var updated = next with { MentionDocumentIds = [.. mentions] };
                await repository.SaveAsync(updated, signature, lead.AfterOn, tx, cancellation);
                if (!await repository.LockCurrentAsync(tx, cancellation))
                    return "superseded";
                await tx.CommitAsync(cancellation);
                progress = updated;
                return null;
            }
            var candidates = await repository.CurrentCandidatesAsync(tx, source, mentions.ToArray(), cancellation);
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);
            // A replacement may add or remove a name; reread the affected cycle.
            if (candidates.Any(current => !current))
            {
                await repository.SaveAsync(initial, signature, lead.AfterOn, tx, cancellation);
                return await FinishInTransactionAsync("incomplete-search", clock.GetUtcNow().AddDays(1), tx);
            }
            var discovered = candidates.Any();
            return await FinishInTransactionAsync(discovered ? "documentary-lead" : "no-documentary-claim",
                clock.GetUtcNow().AddDays(discovered ? 30 : 90), tx, clear: true);
        }

        async Task<string> RestartAsync()
        {
            await using var tx = await db.BeginTransactionAsync(cancellation);
            if (!await repository.LockCurrentAsync(tx, cancellation))
                return "superseded";
            if (!await StillEligibleAsync(cancellation, tx))
                return await FinishInTransactionAsync("lead-unavailable", null, tx, clear: true);
            await repository.SaveAsync(initial, signature, lead.AfterOn, tx, cancellation);
            return await FinishInTransactionAsync("incomplete-search", clock.GetUtcNow().AddDays(1), tx);
        }

        async Task<string> FinishAsync(string result, DateTimeOffset? next, bool clear = false)
        {
            await using var tx = await db.BeginTransactionAsync(token);
            return await FinishInTransactionAsync(result, next, tx, clear);
        }

        async Task<string> FinishInTransactionAsync(string result, DateTimeOffset? next, NpgsqlTransaction tx, bool clear = false) =>
            await repository.FinishAsync(tx, result, next, clear, token) ? result : "superseded";
    }

    internal static bool MentionsApplicant(HearingAsset asset, string givenName, string familyName)
    {
        static string Literal(string value) => string.Join(' ', value.Normalize(NormalizationForm.FormC)
            .ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(givenName) || string.IsNullOrWhiteSpace(familyName))
            return false;
        var name = Literal($"{givenName} {familyName}");
        return asset.Passages.Any(passage => DocumentNormalization.ContainsLiteral(Literal(passage.Text), name));
    }

    private static string CatalogueVersion(HearingAsset asset) =>
        "hearing-catalogue:" + DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            asset.Document.Version,
            asset.Document.PublishedOn,
            asset.Document.ProviderUpdatedAt,
            asset.Document.Title,
            asset.Document.Producer,
            asset.Document.License,
            asset.DepositedOn
        }));
}
