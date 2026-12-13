using System.Net;
using System.Text.Json;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record ParliamentarySearchPage<TReport, TCursor>(
    IReadOnlyList<TReport> Reports, bool Incomplete, TCursor? Next = null)
    where TCursor : class;

internal sealed record PublishedHearingMatch(string Scope, bool? MentionsLead);

internal sealed class ParliamentaryAffiliationSearch(NpgsqlDataSource dataSource, SnapshotStore snapshots)
{
    public async Task<EnrichmentResult> ObserveAsync<TReport, TCursor>(
        EnrichmentClaim claim,
        Func<ProfessionalAffiliationSearchLead, TCursor?, CancellationToken,
            Task<ParliamentarySearchPage<TReport, TCursor>>> search,
        Func<TReport, CancellationToken, Task<ObservationSnapshot?>>? read,
        Func<ObservationSnapshot, TReport, EnrichmentClaim, DocumentarySearchInput?, CancellationToken, Task<SnapshotResult>>? accept,
        CancellationToken token,
        Func<TReport, ProfessionalAffiliationSearchLead, CancellationToken, Task<PublishedHearingMatch>>? readPublished = null)
        where TCursor : class
    {
        var lead = await ProfessionalAffiliationSearchLead.ReadAsync(dataSource, claim.RequestKey, token);
        if (lead is null)
            return new EnrichmentResult("lead-unavailable");

        var progress = claim.Continuation is { } saved
            ? JsonSerializer.Deserialize<SearchProgress<TCursor>>(saved)
            : null;
        // A saved cursor can have been built from newer live evidence before the queue was reconciled.
        var documentaryInput = progress is null
            || (progress.DocumentaryInput?.SequenceEqual(lead.Fingerprint) == true
                && progress.PremiseObservationIds?.SequenceEqual(lead.PremiseObservationIds) == true)
            ? new DocumentarySearchInput(lead.Fingerprint, lead.PremiseObservationIds)
            : null;
        var (reports, incomplete, next) = await search(lead, progress?.Cursor, token);
        incomplete |= progress?.Incomplete == true;
        var mentionedScopes = new HashSet<string>(progress?.MentionedScopes ?? [], StringComparer.Ordinal);
        foreach (var report in reports)
        {
            ObservationSnapshot? snapshot;
            try
            {
                if (readPublished is not null)
                {
                    var published = await readPublished(report, lead, token);
                    if (published.MentionsLead is true)
                        mentionedScopes.Add(published.Scope);
                    else if (published.MentionsLead is false)
                        mentionedScopes.Remove(published.Scope);
                    else
                        incomplete = true;
                    continue;
                }

                snapshot = read is null ? null : await read(report, token);
            }
            catch (Exception error) when (error is InvalidDataException or HttpRequestException
                { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
            {
                incomplete = true;
                continue;
            }

            if (accept is null || snapshot?.PublicationScope is not { Length: > 0 } scope)
            {
                incomplete = true;
                continue;
            }

            var mentionsLead = lead.IsMentionedIn(snapshot);
            if (!mentionsLead && !await snapshots.HasCurrentScopeAsync(snapshot.Source, scope, token))
            {
                mentionedScopes.Remove(scope);
                continue;
            }

            var stored = await accept(snapshot, report, claim, mentionsLead ? documentaryInput : null, token);
            if (stored.Outcome == "superseded")
                return new EnrichmentResult(stored.Outcome, TimeSpan.FromMinutes(1));

            incomplete |= stored.Outcome == "partial";
            if (mentionsLead && stored.Outcome is "accepted" or "unchanged")
                mentionedScopes.Add(scope);
            else if (stored.Outcome is "accepted" or "unchanged" or "withdrawn")
                mentionedScopes.Remove(scope);
        }

        if (next is not null)
            return new EnrichmentResult("search-continuing", TimeSpan.FromMinutes(1),
                Continuation: JsonSerializer.Serialize(new SearchProgress<TCursor>(next, [.. mentionedScopes], incomplete,
                    documentaryInput?.Fingerprint, documentaryInput?.PremiseObservationIds)));

        return incomplete ? new EnrichmentResult("incomplete-search", TimeSpan.FromDays(30))
            : mentionedScopes.Count != 0 ? new EnrichmentResult("report-found", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }

    private sealed record SearchProgress<TCursor>(TCursor Cursor, string[] MentionedScopes, bool Incomplete,
        byte[]? DocumentaryInput = null, long[]? PremiseObservationIds = null);
}
