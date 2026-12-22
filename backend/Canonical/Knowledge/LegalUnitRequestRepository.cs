using Dapper;
using Demotrack.Canonical.Ingestion;
using Npgsql;

namespace Demotrack.Canonical.Knowledge;

// Adapter to the existing durable directory and registry workers. Keep their
// queue name and stock/renewal contract at this boundary.
internal sealed class LegalUnitRequestRepository(NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken token)
{
    internal const int RetryHours = 1;
    internal static readonly string[] TemporaryFailures = ["provider-error", "rate-limited", "inconclusive"];
    private const string Kind = LegalUnitStockEvidence.RequestKind;
    private readonly LegalUnitStockEvidence _stockEvidence = new(db, tx, token);
    private CommandDefinition Command(string sql, object? args = null) => new(sql, args, tx, cancellationToken: token);

    internal async Task<bool> ScheduleRegistryAsync(Guid admitted)
    {
        var edition = await db.QuerySingleOrDefaultAsync<RegistryEdition>(Command("""
            SELECT event_id AS "EventId", source AS "Source" FROM knowledge.current_registry_event
            WHERE import_id = @admitted
            """, new { admitted }));
        if (edition is null)
            return false;

        await db.ExecuteAsync(Command("""
            INSERT INTO knowledge.registry_followup AS pending(kind, event_id, source)
            SELECT kind, @EventId, @Source FROM unnest(@kinds::text[]) kind
            ON CONFLICT (kind, source) DO UPDATE SET event_id = EXCLUDED.event_id, attempts = 0,
                next_attempt_at = statement_timestamp(), failed_at = NULL
            WHERE pending.event_id <> EXCLUDED.event_id
            """, new { edition.EventId, edition.Source, kinds = new[] { "directory", "careers" } }));
        return true;
    }

    private sealed record RegistryEdition(Guid EventId, string Source);

    internal async Task RecheckCareersAsync(string[] keys)
    {
        // Restored databases may also have an employer review worker. Preserve
        // each active edition's event, retry schedule and terminal failure.
        if (!await db.ExecuteScalarAsync<bool>(Command(
                "SELECT to_regclass('knowledge.employer_affiliation_lookup') IS NOT NULL")))
            return;

        await db.ExecuteAsync(Command("""
            INSERT INTO knowledge.registry_followup AS pending(kind, event_id, source, other_inputs_changed)
            SELECT 'careers', active.event_id, active.source, true
            FROM knowledge.current_registry_event active
            WHERE EXISTS (
                SELECT FROM knowledge.direct_organization_siren claim
                JOIN ingestion.organization_observation registrant ON registrant.observation_id = claim.observation_id
                JOIN read_model.projected_position roster ON roster.organization_id = claim.entity_id
                    AND (roster.source, roster.revision) = (active.source, active.revision)
                JOIN read_model.projected_identity person ON person.entity_id = roster.person_id
                    AND (person.source, person.revision, person.document_id) = (roster.source, roster.revision, roster.document_id)
                JOIN read_model.projected_identity applicant ON applicant.normalized_name = person.normalized_name
                CROSS JOIN LATERAL read_model.mobility_opinion_subject_proof(applicant.observation_id) subject
                WHERE claim.batch_id = active.import_id AND claim.siren = ANY(@keys) AND claim.purpose = 'identity'
                    AND registrant.organization_kind = 'registered_interest_organization'
                    AND person.kind = 'person' AND applicant.kind = 'person')
            ON CONFLICT (kind, source) DO UPDATE SET other_inputs_changed = true WHERE pending.event_id = EXCLUDED.event_id
            """, new { keys }));
    }

    internal async Task InvalidateAsync(string[] affected, string[] withdrawnUnits)
    {
        var requests = (await db.QueryAsync<string>(Command("""
            SELECT request_key FROM knowledge.enrichment_request
            WHERE kind = @Kind AND admission_event_id IS NOT NULL AND request_key = ANY(@affected)
                AND outcome IS DISTINCT FROM 'withdrawn'
            """, new { Kind, affected }))).ToArray();
        if (requests.Length == 0)
            return;

        // The sponsor view supplies current evidence for every supported
        // family. A retired observation or party cannot revive its lease.
        // Read a single live witness per number. A large ANY predicate pushed
        // through every producer's joins can exhaust the projection timeout.
        var sponsored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var numbers in requests.Chunk(2048))
        {
            sponsored.UnionWith(await db.QueryAsync<string>(Command("""
                SELECT requested.siren
                FROM unnest(@numbers::text[]) requested(siren)
                CROSS JOIN LATERAL (
                    SELECT FROM knowledge.directory_sponsor support
                    WHERE support.siren = requested.siren
                      AND support.registry_identifiers @> ARRAY['siren:' || requested.siren]
                    LIMIT 1
                ) present
                """, new { numbers })));
        }

        var stockKeys = requests.Intersect(withdrawnUnits).ToArray();
        var evidence = await _stockEvidence.ReadAsync(stockKeys);
        var retired = evidence.Where(item => IsWithdrawn(item.Value)).Select(item => item.Key);
        var invalid = requests.Where(key => !sponsored.Contains(key)).Union(retired).ToArray();
        if (invalid.Length == 0)
            return;

        await db.ExecuteAsync(Command("""
            UPDATE knowledge.enrichment_request SET outcome = 'withdrawn', next_attempt_at = NULL,
                lease_token = NULL, lease_expires_at = NULL
            WHERE kind = @Kind AND request_key = ANY(@invalid) AND admission_event_id IS NOT NULL
                AND outcome IS DISTINCT FROM 'withdrawn'
            """, new { Kind, invalid }));
    }

    internal async Task<Stock?> ReadStockAsync(string siren, DateTime? at = null)
    {
        var evidence = await _stockEvidence.ReadAsync([siren]);
        var now = at ?? await db.ExecuteScalarAsync<DateTime>(Command("SELECT statement_timestamp()"));
        return ResolveStock(evidence[siren], now);
    }

    internal Task RequestAsync(Guid? admitted = null, string[]? holders = null, string? target = null) =>
        RequestAsync(admitted, holders ?? [], target is null ? [] : [target]);

    internal Task RequestTargetsAsync(string[] numbers) => RequestAsync(null, [], numbers);

    private async Task RequestAsync(Guid? admitted, string[] holders, string[] targets)
    {
        await db.ExecuteAsync(Command("SET LOCAL jit = off; SET LOCAL plan_cache_mode = force_custom_plan"));
        var contributions = await db.QueryAsync<Sponsor>(Command("""
            SELECT sponsor.siren AS "Siren", sponsor.document_id AS "DocumentId", sponsor.priority AS "Priority",
                event.event_id AS "EventId", sponsor.observation_id AS "ObservationId", sponsor.batch_id AS "BatchId",
                sponsor.on_buyer_change AS "OnBuyerChange", sponsor.registry_identifiers AS "RegistryIdentifiers"
            FROM knowledge.directory_sponsor sponsor JOIN events.event_journal event ON event.import_id = sponsor.batch_id
            WHERE sponsor.batch_id = @admitted::uuid OR sponsor.siren = ANY(@holders::text[])
                OR (sponsor.siren = ANY(@targets::text[]) AND sponsor.registry_identifiers @> ARRAY['siren:' || sponsor.siren])
            """, new { admitted, holders, targets }));
        var holderKeys = holders.ToHashSet(StringComparer.Ordinal);
        var targetKeys = targets.ToHashSet(StringComparer.Ordinal);
        var sponsors = contributions.Where(sponsor => sponsor.BatchId == admitted ||
            sponsor.OnBuyerChange && holderKeys.Contains(sponsor.Siren) ||
            targetKeys.Contains(sponsor.Siren) && sponsor.RegistryIdentifiers.Contains("siren:" + sponsor.Siren, StringComparer.Ordinal))
            .GroupBy(sponsor => sponsor.Siren, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(sponsor => sponsor.Priority).ThenBy(sponsor => sponsor.DocumentId)
                .ThenBy(sponsor => sponsor.ObservationId).First())
            .OrderBy(sponsor => sponsor.Siren, StringComparer.Ordinal).ToArray();
        if (sponsors.Length == 0)
            return;

        var keys = sponsors.Select(sponsor => sponsor.Siren).ToArray();
        var evidence = await _stockEvidence.ReadAsync(keys);
        var now = await db.ExecuteScalarAsync<DateTime>(Command("SELECT statement_timestamp()"));
        var incoming = sponsors.ToDictionary(sponsor => sponsor.Siren,
            sponsor => Admit(sponsor, ResolveStock(evidence[sponsor.Siren], now), now), StringComparer.Ordinal);

        // Lock both existing and new requests in the same key order as the
        // other queue callers. PostgreSQL takes the conflicting row lock even
        // with a false update predicate. No active lease is rewritten here.
        var inserted = (await db.QueryAsync<string>(Command("""
            INSERT INTO knowledge.enrichment_request AS existing
                (kind, request_key, input_revision, priority, admission_event_id, next_attempt_at, outcome)
            SELECT @Kind, entry.siren, entry.document_id, entry.priority, entry.event_id, entry.due, entry.outcome
            FROM unnest(@keys::text[], @documents::bigint[], @priorities::integer[], @events::uuid[],
                @deadlines::timestamptz[], @outcomes::text[]) entry(siren, document_id, priority, event_id, due, outcome)
            ORDER BY entry.siren
            ON CONFLICT (kind, request_key) DO UPDATE SET request_key = EXCLUDED.request_key WHERE false
            RETURNING request_key
            """, RequestRows(incoming.Values.ToArray())))).ToHashSet(StringComparer.Ordinal);

        var remaining = keys.Where(key => !inserted.Contains(key)).ToArray();
        if (remaining.Length == 0)
            return;
        var existing = await db.QueryAsync<Existing>(Command("""
            SELECT request_key AS "Siren", priority AS "Priority", admission_event_id AS "EventId", outcome AS "Outcome",
                next_attempt_at AS "NextAttemptAt", attempts AS "Attempts", lease_token AS "LeaseToken",
                lease_expires_at AS "LeaseExpiresAt", continuation AS "Continuation"
            FROM knowledge.enrichment_request WHERE kind = @Kind AND request_key = ANY(@remaining)
            """, new { Kind, remaining }));
        var updates = existing.Where(request => CanRenew(request, now))
            .Select(request => Renew(request, incoming[request.Siren], now)).ToArray();
        if (updates.Length == 0)
            return;

        await db.ExecuteAsync(Command("""
            UPDATE knowledge.enrichment_request AS existing SET input_revision = entry.document_id,
                admission_event_id = entry.event_id, priority = entry.priority, next_attempt_at = entry.due,
                outcome = entry.outcome, attempts = entry.attempts, lease_token = NULL, lease_expires_at = NULL
            FROM unnest(@keys::text[], @documents::bigint[], @priorities::integer[], @events::uuid[],
                @deadlines::timestamptz[], @outcomes::text[], @attempts::integer[])
                entry(siren, document_id, priority, event_id, due, outcome, attempts)
            WHERE (existing.kind, existing.request_key) = (@Kind, entry.siren)
            """, RequestRows(updates)));
    }

    private static bool IsWithdrawn(LegalUnitStockEvidence.Evidence evidence) => evidence.LegacyWithdrawn ||
        evidence.Capture is { } capture && (capture.DocumentWithdrawn || capture.ObservationWithdrawn ||
            capture.Outcome == "checked" && !capture.HasPublicObservation);

    private static Stock? ResolveStock(LegalUnitStockEvidence.Evidence evidence, DateTime now)
    {
        if (IsWithdrawn(evidence))
            return new("withdrawn", null);
        if (evidence.Capture is { } capture && capture.CollectedAt.AddDays(30) > now)
            return new(capture.Outcome, capture.CollectedAt.AddDays(30));
        return null;
    }

    private static Pending Admit(Sponsor sponsor, Stock? stock, DateTime now) =>
        new(sponsor.Siren, sponsor.DocumentId, sponsor.Priority, sponsor.EventId, stock?.Outcome,
            stock is null ? now : stock.ValidUntil, 0);

    private static bool CanRenew(Existing request, DateTime now)
    {
        // The operator and a new sponsor can both reach this row before lease recovery.
        var expired = request.LeaseExpiresAt is { } until &&
            (request.Attempts >= EnrichmentQueue.MaxAttempts ? until.AddHours(RetryHours) : until) <= now;
        return (request.LeaseToken is null || expired) && request.Continuation is null &&
            (request.Outcome is "withdrawn" or "unattested" || request.EventId is null || expired ||
                request.NextAttemptAt is null && request.Outcome is { } failure && TemporaryFailures.Contains(failure));
    }

    private static Pending Renew(Existing existing, Pending requested, DateTime now)
    {
        var next = existing.Outcome is "withdrawn" or "unattested" || requested.Outcome == "withdrawn"
            ? requested.NextAttemptAt : Latest(existing.NextAttemptAt, requested.NextAttemptAt);
        var outcome = existing.NextAttemptAt > now && existing.Outcome == "no-result" && requested.Outcome is null
            ? existing.Outcome : requested.Outcome;
        return requested with
        {
            Priority = existing.EventId == requested.EventId ? existing.Priority : Math.Max(existing.Priority, requested.Priority),
            NextAttemptAt = next,
            Outcome = outcome,
            Attempts = existing.EventId is null && existing.Outcome is null && requested.Outcome is null ? existing.Attempts : 0
        };
    }

    private static DateTime? Latest(DateTime? first, DateTime? second) =>
        second is null || first > second ? first : second;

    private static object RequestRows(Pending[] requests) => new
    {
        Kind,
        keys = requests.Select(request => request.Siren).ToArray(),
        documents = requests.Select(request => request.DocumentId).ToArray(),
        priorities = requests.Select(request => request.Priority).ToArray(),
        events = requests.Select(request => request.EventId).ToArray(),
        deadlines = requests.Select(request => request.NextAttemptAt).ToArray(),
        outcomes = requests.Select(request => request.Outcome).ToArray(),
        attempts = requests.Select(request => request.Attempts).ToArray()
    };

    private sealed record Sponsor
    {
        public required string Siren { get; init; }
        public required long DocumentId { get; init; }
        public required int Priority { get; init; }
        public required Guid EventId { get; init; }
        public required long ObservationId { get; init; }
        public required Guid BatchId { get; init; }
        public required bool OnBuyerChange { get; init; }
        public required string[] RegistryIdentifiers { get; init; }
    }
    internal sealed record Stock(string Outcome, DateTime? ValidUntil);
    private sealed record Pending(string Siren, long DocumentId, int Priority, Guid EventId, string? Outcome,
        DateTime? NextAttemptAt, int Attempts);
    private sealed record Existing(string Siren, int Priority, Guid? EventId, string? Outcome,
        DateTime? NextAttemptAt, int Attempts, Guid? LeaseToken, DateTime? LeaseExpiresAt, string? Continuation);
}
