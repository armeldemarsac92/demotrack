using System.Net;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record ParliamentarySearchPage<TReport, TCursor>(
    IReadOnlyList<TReport> Reports, bool Incomplete, TCursor? Next = null)
    where TCursor : class;

internal sealed class ParliamentaryAffiliationSearch(NpgsqlDataSource dataSource, SnapshotStore snapshots)
{
    public async Task<EnrichmentResult> ObserveAsync<TReport, TCursor>(
        EnrichmentClaim claim, string publicationSource, Func<TReport, string?> reportScope,
        Func<ProfessionalAffiliationSearchLead, TCursor?, CancellationToken,
            Task<ParliamentarySearchPage<TReport, TCursor>>> search,
        Func<TReport, CancellationToken, Task<ObservationSnapshot?>>? read,
        Func<ObservationSnapshot, TReport, EnrichmentClaim, DocumentarySearchInput?, CancellationToken, Task<SnapshotResult>>? accept,
        CancellationToken token)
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
        var allowHistoricalProjection = read is null;
        foreach (var report in reports)
        {
            var lookupScope = reportScope(report);
            if (lookupScope is not null &&
                await ReadPublishedMatchAsync(publicationSource, lookupScope, lead, allowHistoricalProjection, token) is { } published)
            {
                if (published.MentionsLead is true)
                    mentionedScopes.Add(lookupScope);
                else if (published.MentionsLead is false)
                    mentionedScopes.Remove(lookupScope);
                else
                    incomplete = true;
                continue;
            }

            ObservationSnapshot? snapshot;
            try
            {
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

            incomplete |= stored.Outcome is "partial" or "preserved-current-edition";
            if (mentionsLead && stored.Outcome is "accepted" or "unchanged")
                mentionedScopes.Add(scope);
            else if (stored.Outcome is "accepted" or "unchanged" or "withdrawn")
                mentionedScopes.Remove(scope);
        }

        if (next is not null)
            return new EnrichmentResult("search-continuing", TimeSpan.FromMinutes(1),
                Continuation: JsonSerializer.Serialize(new SearchProgress<TCursor>(next, [.. mentionedScopes], incomplete,
                    documentaryInput?.Fingerprint, documentaryInput?.PremiseObservationIds)));

        if (!incomplete && progress is not null)
        {
            foreach (var scope in progress.MentionedScopes.Where(mentionedScopes.Contains))
            {
                // A saved match can outlive the proof even if the lead and its search cursor did not change.
                var published = await ReadPublishedMatchAsync(publicationSource, scope, lead, allowHistoricalProjection, token);
                if (published is null || published.MentionsLead is true)
                    continue;

                mentionedScopes.Remove(scope);
                if (published.MentionsLead is null)
                {
                    incomplete = true;
                    break;
                }
            }
        }

        return incomplete ? new EnrichmentResult("incomplete-search", TimeSpan.FromDays(30))
            : mentionedScopes.Count != 0 ? new EnrichmentResult("report-found", TimeSpan.FromDays(30))
            : new EnrichmentResult("no-documentary-claim", TimeSpan.FromDays(90));
    }

    private async Task<PublishedHearingMatch?> ReadPublishedMatchAsync(string source, string scope,
        ProfessionalAffiliationSearchLead lead, bool allowHistoricalProjection, CancellationToken token)
    {
        // A past admission keeps the scope on this path even after withdrawal. Only current projected proof can answer it.
        await using var connection = await dataSource.OpenConnectionAsync(token);
        return await connection.QuerySingleOrDefaultAsync<PublishedHearingMatch>(new CommandDefinition("""
            WITH projected AS (
                SELECT batch.id, admission.admitted, admission.active
                FROM knowledge.scope_projection AS publication
                JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                    (publication.source, publication.scope, publication.revision)
                CROSS JOIN LATERAL (
                    SELECT count(*) > 0 AS admitted, bool_or(binding.withdrawn_at IS NULL) AS active
                    FROM knowledge.document_analysis_binding AS binding
                    WHERE binding.admitted_batch_id = batch.id AND (binding.kind, binding.request_key) = (@source, @scope)
                ) AS admission
                WHERE (publication.source, publication.scope) = (@source, @scope)
                  AND (@allowHistoricalProjection OR EXISTS (
                      SELECT FROM ingestion.source_scope AS current
                      WHERE (current.source, current.scope, current.revision) =
                          (publication.source, publication.scope, publication.revision)
                  ))
            )
            SELECT (SELECT CASE WHEN EXISTS (
                SELECT FROM ingestion.public_observation AS observed
                JOIN ingestion.position_observation AS position ON position.observation_id = observed.id
                JOIN ingestion.person_observation AS person ON (person.batch_id, person.source_entity_id) =
                    (position.batch_id, position.person_key)
                JOIN LATERAL ingestion.public_observation_by_id(person.observation_id) AS person_proof ON true
                WHERE observed.batch_id = projected.id AND person.normalized_name = @fullName
                  AND position.affiliation_identity_role = 'mention'
                  AND coalesce(position.affiliation_hearing_on, position.source_published_on, observed.observed_on) > @after
                  AND (@allowHistoricalProjection OR EXISTS (
                      SELECT FROM ingestion.organization_observation AS organization
                      JOIN LATERAL ingestion.public_observation_by_id(organization.observation_id) AS organization_proof ON true
                      WHERE (organization.batch_id, organization.source_entity_id) = (position.batch_id, position.organization_key)
                  ))
            ) THEN true WHEN projected.active THEN false END
            FROM projected WHERE @allowHistoricalProjection OR projected.admitted) AS "MentionsLead"
            WHERE @allowHistoricalProjection OR EXISTS (
                SELECT FROM knowledge.document_analysis_binding AS binding
                WHERE (binding.kind, binding.request_key) = (@source, @scope) AND binding.admitted_batch_id IS NOT NULL
            )
            """, new
        {
            source,
            scope,
            allowHistoricalProjection,
            fullName = ObservationNames.Normalize($"{lead.GivenName} {lead.FamilyName}"),
            after = lead.AfterOn
        }, cancellationToken: token));
    }

    private sealed record PublishedHearingMatch(bool? MentionsLead);

    private sealed record SearchProgress<TCursor>(TCursor Cursor, string[] MentionedScopes, bool Incomplete,
        byte[]? DocumentaryInput = null, long[]? PremiseObservationIds = null);
}
