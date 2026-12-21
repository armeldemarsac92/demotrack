using System.Globalization;
using System.Net;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed class BodaccMandates(NpgsqlDataSource dataSource, IHttpClientFactory clients, TimeProvider clock,
    IServiceProvider services)
{
    internal const string Source = "bodacc";
    private const int RetryHours = 24;
    private const string CatalogueUrl = "https://www.bodacc.fr/explore/dataset/annonces-commerciales/";
    private readonly EnrichmentQueue queue = new(dataSource);

    private sealed record Mandate(long PositionId, string RequestHash, string GivenName, string FamilyName,
        string OrganizationName, string Title, DateOnly FromDay, DateOnly ThroughDay, string DeclaredStart, string DeclaredEnd);
    private sealed record Prior(string Id, DateOnly PublishedOn, string Sha256, string Siren, string? StartedOn);

    internal const string BodaccForPositions = """
        WITH candidates AS MATERIALIZED (
            SELECT observation_id, external_id, person_id FROM read_model.projected_position
            WHERE observation_id = ANY(@ids) AND source = 'hatvp'
        )
        """;

    internal const string BodaccMandateMatches = """
        , matches AS MATERIALIZED (
            SELECT mandate.*
            FROM candidates AS candidate
            JOIN ingestion.source_scope AS scope ON (scope.source, scope.scope) = ('bodacc', candidate.external_id)
            JOIN ingestion.batch AS batch ON (batch.source, batch.publication_scope, batch.revision) =
                (scope.source, scope.scope, scope.revision)
            CROSS JOIN LATERAL (
                SELECT mandate.* FROM read_model.bodacc_mandate AS mandate
                WHERE (mandate.batch_id, mandate.position_observation_id, mandate.person_id) =
                      (batch.id, candidate.observation_id, candidate.person_id)
                LIMIT 1
            ) AS mandate
            ORDER BY mandate.position_observation_id LIMIT @limit
        )
        """;

    internal const string EffectiveDateSql = """
        coalesce(proof.verified_facts::jsonb ->> 'effectiveOn', proof.verified_facts::jsonb ->> 'startedOn',
                 proof.verified_facts::jsonb #>> '{verifiedFacts,startedOn}',
                 proof.verified_facts::jsonb #>> '{verifiedFacts,role,startedOn}')
        """;

    private const string Current = """
        SELECT p.position_observation_id AS PositionId, p.request_hash AS RequestHash,
               p.given_name AS GivenName, p.family_name AS FamilyName, p.organization_name AS OrganizationName,
               p.title, p.from_day AS FromDay, p.through_day AS ThroughDay,
               p.declared_start AS DeclaredStart, p.declared_end AS DeclaredEnd
        FROM events.event_journal AS e
        JOIN ingestion.observation AS o ON (o.batch_id, o.external_id) = (e.import_id, @RequestKey)
        CROSS JOIN LATERAL (
            SELECT * FROM ingestion.bodacc_mandate_request AS candidate
            WHERE candidate.position_observation_id = o.id LIMIT 1
        ) AS p
        WHERE (e.event_id, e.revision) = (@AdmissionEventId, @InputRevision);
        """;

    public async Task<string> RunAsync(int size, CancellationToken token)
    {
        await queue.RecoverExpiredAsync(Source, size, RetryHours, """
            SELECT FROM events.event_journal AS e
            JOIN ingestion.observation AS o ON (o.batch_id, o.external_id) = (e.import_id, r.request_key)
            CROSS JOIN LATERAL (
                SELECT FROM ingestion.bodacc_mandate_request
                WHERE position_observation_id = o.id LIMIT 1
            ) AS allowed
            WHERE (e.event_id, e.revision) = (r.admission_event_id, r.input_revision)
            """, token);
        using var client = clients.CreateClient(Source);
        var cache = new Dictionary<Mandate, (BiographyOrganizationAttestation? Attestation, string? EndedSiren, bool Pending)>();
        var outcome = "idle";
        for (var index = 0; index < size; index++)
        {
            var claim = await queue.ClaimAsync(Source, token, requireAdmission: true);
            if (claim is null)
                break;

            await using var db = dataSource.CreateConnection();
            var mandate = await db.QuerySingleOrDefaultAsync<Mandate>(new CommandDefinition(Current, claim, cancellationToken: token));
            if (mandate is null)
            {
                await queue.FinishAsync(claim, "withdrawn", token);
                continue;
            }

            var prior = await ReadNoticesAsync(db, null, claim, mandate, token);
            var corrections = new HashSet<string>(StringComparer.Ordinal);
            var key = mandate with { PositionId = 0, RequestHash = "" };
            try
            {
                if (prior.Length > 0)
                    await BodaccNotices.NoCorrectionAsync(client, prior.Select(p => p.Id).ToArray(),
                        prior.Min(p => p.PublishedOn), DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime),
                        token, requireComplete: true, reportCorrection: id => corrections.Add(id));

                if (!cache.ContainsKey(key))
                {
                    var readings = new BodaccAdministration.Readings(services);
                    var check = await BiographyBodaccEvidence.CheckMandateAsync(client, clock, mandate.GivenName,
                        mandate.FamilyName, mandate.OrganizationName, mandate.Title, mandate.FromDay, mandate.ThroughDay,
                        mandate.DeclaredStart, mandate.DeclaredEnd, readings.ReadAsync, id => corrections.Add(id), token);
                    cache[key] = (check.Attestation, check.EndedSiren, readings.Pending);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is BodaccHistoryIncompleteException or HttpRequestException or OperationCanceledException or IOException)
            {
                var now = clock.GetUtcNow();
                if (BodaccNotices.IsRefusal(error))
                {
                    var cooldown = (error as BodaccHistoryIncompleteException)?.RetryAfter;
                    await EnrichmentQueue.FinishAsync(db, null, claim, "refused", null, false, token,
                        blockedUntil: now + cooldown);
                    return "refused";
                }
                var state = error switch
                {
                    BodaccRetryAfterException => "rate-limited",
                    BodaccHistoryIncompleteException => "history-incomplete",
                    _ => "retry"
                };
                var delay = error is BodaccRetryAfterException retry ? retry.Delay : TimeSpan.FromMinutes(15);
                var next = now + delay;
                var tomorrow = now.AddHours(RetryHours);
                await EnrichmentQueue.FinishAsync(db, null, claim, state, next, true, token,
                    nextCycle: next > tomorrow ? next : tomorrow);
                if (error is not BodaccHistoryIncompleteException)
                    return state;
                outcome = state;
                continue;
            }
            finally
            {
                // A correction applies even when a later page failed or this lease has expired.
                foreach (var id in corrections)
                    await new SnapshotStore(dataSource).WithdrawAsync(Source, "document", id, CancellationToken.None);
            }

            var (attestation, endedSiren, pending) = cache[key];
            if (pending)
            {
                // A missing independent reading is neither a negative check nor a revocation.
                await EnrichmentQueue.FinishAsync(db, null, claim, "analysis-queued", clock.GetUtcNow().AddHours(1), false, token);
                outcome = "analysis-queued";
                continue;
            }
            outcome = await PublishAsync(db, claim, mandate, attestation, endedSiren, token);
        }
        return outcome;
    }

    private static async Task<Prior[]> ReadNoticesAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        EnrichmentClaim claim, Mandate mandate, CancellationToken token)
    {
        return (await db.QueryAsync<Prior>(new CommandDefinition($$"""
            SELECT d.external_id AS Id, d.published_on AS PublishedOn, d.sha256, check_row.siren,
                   {{EffectiveDateSql}} AS StartedOn
            FROM ingestion.source_scope AS scope
            JOIN ingestion.batch AS b ON (b.source, b.publication_scope, b.revision) =
                (scope.source, scope.scope, scope.revision)
            JOIN ingestion.bodacc_mandate_check AS check_row ON check_row.batch_id = b.id
            JOIN ingestion.bodacc_mandate_notice AS proof ON proof.batch_id = b.id
            JOIN ingestion.document AS d ON d.id = proof.document_id
            WHERE scope.source = 'bodacc' AND scope.scope = @RequestKey AND check_row.request_hash = @RequestHash
              AND NOT ingestion.bodacc_notice_withdrawn(d.external_id)
              AND coalesce(ingestion.bodacc_reading_is_current(d.external_id, proof.verified_facts::jsonb->'reading'), true)
            """, new { claim.RequestKey, mandate.RequestHash }, tx, cancellationToken: token))).ToArray();
    }

    private async Task<string> PublishAsync(NpgsqlConnection db, EnrichmentClaim claim, Mandate mandate,
        BiographyOrganizationAttestation? attestation, string? endedSiren, CancellationToken token)
    {
        await db.OpenAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        await SnapshotStore.LockSourceAsync(db, tx, Source, token);
        await db.ExecuteAsync(new CommandDefinition("SELECT revision FROM ingestion.source WHERE key = 'hatvp' FOR SHARE",
            transaction: tx, cancellationToken: token));
        if (!await EnrichmentQueue.LockCurrentAsync(db, tx, claim, token))
            return "superseded";
        var now = clock.GetUtcNow();
        if (await db.QuerySingleOrDefaultAsync<Mandate>(new CommandDefinition(Current, claim, tx, cancellationToken: token)) != mandate)
            return await FinishAsync("withdrawn", null);

        var notices = attestation?.Sources ?? [];
        if (attestation is not null)
        {
            if (!EntrepriseConnector.IsSiren(attestation.Siren) || notices is not [var first, var second] ||
                first.Document.ExternalId == second.Document.ExternalId || first.Document.PublishedAt is null ||
                second.Document.PublishedAt is null || first.Document.PublishedAt == second.Document.PublishedAt)
                throw new InvalidDataException("Le mandat requiert deux avis indépendants et datés.");

            if (await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (
                    SELECT FROM unnest(@ids::text[], @versions::text[], @facts::text[]) AS n(id, version, facts)
                    WHERE ingestion.bodacc_notice_withdrawn(id)
                       OR ingestion.bodacc_reading_is_current(id, facts::jsonb->'reading') IS FALSE
                       OR EXISTS (SELECT FROM ingestion.withdrawal WHERE source = 'bodacc' AND external_id = n.version)
                )
                """, new
            {
                ids = notices.Select(n => n.Document.ExternalId).ToArray(),
                versions = notices.Select(n => n.Document.Id).ToArray(),
                facts = notices.Select(n => n.VerifiedFactsJson).ToArray()
            }, tx, cancellationToken: token)))
                return await FinishAsync("withdrawn", now.AddDays(30));
        }

        // Do not replace a confirmed pair by an omission, or lose an effective date on a partial reread.
        var prior = await ReadNoticesAsync(db, tx, claim, mandate, token);
        if (prior.Length == 2 && prior[0].Siren != endedSiren)
        {
            if (attestation?.Siren != prior[0].Siren || prior.Any(p => p.StartedOn is not null &&
                !notices.Any(n => n.Document.ExternalId == p.Id && n.VerifiedFactsJson is { } json &&
                    JsonSerializer.Deserialize<JsonElement>(json).TryGetProperty("startedOn", out var date) &&
                    date.GetString() == p.StartedOn)))
                return await FinishAsync("preserved-current-edition", now.AddDays(30));
            if (prior.All(p => notices.Any(n => (n.Document.ExternalId, n.Document.Sha256) == (p.Id, p.Sha256))))
                return await FinishAsync("confirmed", now.AddDays(30));
        }

        var outcome = attestation is null ? "no-result" : "confirmed";
        // Three attempts in a monthly cycle, then the longer interval for a new check.
        var due = now.AddDays(attestation is null && claim.Attempts >= 3 ? 90 : 30);
        if (attestation is null && await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                SELECT FROM ingestion.source_scope s JOIN ingestion.batch b
                  ON (b.source, b.publication_scope, b.revision) = (s.source, s.scope, s.revision)
                JOIN ingestion.bodacc_mandate_check c ON c.batch_id = b.id
                WHERE s.source = 'bodacc' AND s.scope = @RequestKey AND c.request_hash = @RequestHash AND c.outcome = 'no-result'
            )
            """, new { claim.RequestKey, mandate.RequestHash }, tx, cancellationToken: token)))
            return await FinishAsync(outcome, due);
        var sha = DocumentExtraction.Digest(JsonSerializer.Serialize(new
        {
            mandate.RequestHash,
            outcome,
            Siren = attestation?.Siren,
            Notices = notices.Select(n => new { n.Document.ExternalId, n.Document.Sha256 })
        }));
        var document = new ObservationDocument($"bodacc:mandate-check:{claim.RequestKey}", "mandate-v1",
            "DILA / BODACC", "Vérification d’un mandat social déclaré", CatalogueUrl,
            "Licence ouverte 2.0", now, null, sha);
        var snapshot = new ObservationSnapshot(Source, document, [], 1, 0, new Dictionary<string, int>()) { ReviewOnly = true };
        var accepted = await SnapshotStore.AcceptAsync(db, tx, snapshot, claim.RequestKey, null, token);
        if (accepted.BatchId is not { } batchId)
            return await FinishAsync(accepted.Outcome, null);

        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.bodacc_mandate_check (batch_id, position_observation_id, collected_at, outcome, siren, request_hash)
            VALUES (@batchId, @PositionId, @now, @outcome, @siren, @RequestHash)
            """, new { batchId, mandate.PositionId, now, outcome, siren = attestation?.Siren, mandate.RequestHash },
            tx, cancellationToken: token));
        for (var index = 0; index < notices.Length; index++)
            await AddNoticeAsync(db, tx, batchId, notices[index], (short)(index + 1), token);
        return await FinishAsync(outcome, due);

        async Task<string> FinishAsync(string state, DateTimeOffset? next)
        {
            if (!await EnrichmentQueue.FinishAsync(db, tx, claim, state, next, state == "no-result" && claim.Attempts < 3, token))
                return "superseded";
            await tx.CommitAsync(token);
            return state;
        }
    }

    private static async Task AddNoticeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid batchId,
        BiographyOrganizationEvidence proof, short ordinal, CancellationToken token)
    {
        var document = proof.Document;
        await connection.ExecuteAsync(new CommandDefinition("""
            WITH notice AS (
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                                                collected_at, published_on, sha256)
                VALUES ('bodacc', @ExternalId, @Id, @Producer, @Title, @Url, @License, @collectedAt, @publishedOn, @Sha256)
                ON CONFLICT (source, external_id, version, sha256) DO UPDATE SET sha256 = EXCLUDED.sha256
                RETURNING id
            )
            INSERT INTO ingestion.bodacc_mandate_notice (batch_id, ordinal, document_id, locator, nature, record_url,
                                                        verified_facts)
            SELECT @batchId, @ordinal, id, @Locator, @Nature, @RecordUrl, @VerifiedFactsJson FROM notice
            """, new
        {
            batchId,
            ordinal,
            proof.Locator,
            proof.Nature,
            proof.RecordUrl,
            proof.VerifiedFactsJson,
            document.ExternalId,
            document.Id,
            document.Producer,
            document.Title,
            document.Url,
            document.License,
            document.Sha256,
            collectedAt = DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture)
                    .ToUniversalTime(),
            publishedOn = DateOnly.ParseExact(document.PublishedAt!, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue)
        },
            transaction, cancellationToken: token));
    }
}
