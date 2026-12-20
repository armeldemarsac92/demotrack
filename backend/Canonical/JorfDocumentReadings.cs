using System.Globalization;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed partial record JorfReading
{
    internal sealed record Input(Guid BatchId, JorfAct Act, JorfArticleScope Article, DocumentApproval Approval,
        string Request, Func<bool> Permitted, bool Partial = false, string? Timing = null);

    internal sealed record Denial(Guid Batch, string Text, string Article, DateOnly Day, string Proof, Guid Review);

    // Continue only jobs left due by the common analysis queue. A missed retry
    // must not require downloading a stock again or republishing an entire daily.
    private sealed record Capture(Guid BatchId, JorfSnapshot Archive, string[] Passages, string ArticleId,
        string TextId, DateOnly PublishedOn, string Path, JorfConnector.StockCabinetEvidence? Issuer);

    internal const string BatchStock = "Canonical:JorfResponses:BatchStock";

    private const string NewerStock = """
        SELECT b.source, b.revision
        FROM ingestion.batch b
        WHERE b.source = origin.source AND article.published_on BETWEEN b.coverage_start AND b.coverage_end
          AND (b.edition_order, b.revision) > (origin.edition_order, origin.revision)
          AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = b.document_id)
        ORDER BY b.edition_order DESC, b.revision DESC LIMIT 1
        """;

    internal static DocumentBatchSource BatchSource(NpgsqlDataSource dataSource, IConfiguration configuration)
    {
        return new(JorfConnector.Source, () => BatchOptions(configuration).Enabled, Allowed,
            (reader, token) => ResumeAsync(dataSource, configuration, reader, null, token));

        async Task<HashSet<long>> Allowed(NpgsqlConnection db, long[] documents, CancellationToken token)
        {
            var active = await db.QueryAsync<(long Id, string Article, string Sha256, string Reference, string Destination)>(new CommandDefinition($"""
                SELECT article.id, article.analysis_input ->> 'ArticleId', source.sha256, article.analysis_input ->> 'Authorization',
                       article.analysis_input ->> 'Destination'
                FROM ingestion.document article
                JOIN ingestion.batch origin ON origin.id = (article.analysis_input ->> 'BatchId')::uuid
                JOIN ingestion.document source ON source.id = origin.document_id
                WHERE article.id = ANY(@documents) AND article.source = 'jorf'
                  AND origin.source = article.source AND origin.coverage_start IS NOT NULL
                  AND article.analysis_input -> 'Archive' ->> 'Stock' IS NOT NULL
                  AND source.sha256 = article.analysis_input ->> 'ArchiveSha256'
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = source.id)
                  AND NOT EXISTS ({NewerStock})
                  AND (origin.coverage_start <> DATE '1990-01-01' OR origin.coverage_end <> source.published_on
                       OR origin.id = (SELECT latest.id {JorfStock.PublishedStock}))
                """, new { documents }, cancellationToken: token));
            return active.Where(item =>
            {
                var right = DocumentTransfer.Find(configuration, JorfStock.Authorizations, item.Article, item.Sha256, publication: true);
                return right is { Online: true } && right.Reference == item.Reference && right.Destination == item.Destination;
            }).Select(item => item.Id).ToHashSet();
        }
    }

    private static (bool Enabled, bool Daily) BatchOptions(IConfiguration configuration)
    {
        bool Read(string key, bool fallback)
        {
            if (configuration[key] is not { } value)
                return fallback;
            return bool.TryParse(value, out var enabled) ? enabled : throw new InvalidDataException(key);
        }

        if (!Read(BatchStock, false))
            return (false, false);
        var jorf = Read("Sync:Sources:jorf", true);
        return (true, Read("Sync:Enabled", true) && jorf);
    }

    internal static async Task<SnapshotResult?> ResumeAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, HashSet<string>? articles, CancellationToken token)
    {
        await using var db = dataSource.CreateConnection();
        var follow = articles is null;
        var (enabled, daily) = BatchOptions(configuration);
        var grants = configuration.GetSection(JorfStock.Authorizations).GetChildren()
            .Where(item => item["Id"] is { } id && (articles is null || articles.Contains(id))).ToArray();
        if (follow && (grants.Length == 0 || daily && await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT FROM ingestion.pending_jorf_daily_issues(@MappingRevision) WHERE first_check)
            """, new { JorfStock.MappingRevision }, cancellationToken: token))))
            return null;

        var due = await DocumentAdmission.DueAsync(db, JorfConnector.Source, "ArticleId", "ArchiveSha256", grants, token);
        // A daily issue can become due after a rate limit as well as a budget wait.
        var captures = due.Select(x => (x.Id, Stored: x.Json is null ? null : JsonSerializer.Deserialize<Capture>(x.Json),
            x.Deferred)).OrderBy(x => x.Stored?.Archive.Stock is not null);
        List<string> preferred = [];
        SnapshotResult? latest = null;
        foreach (var (id, stored, deferred) in captures)
        {
            if (stored is null)
            {
                await DocumentAdmission.FinishAsync(db, null, [id], "withdrawn", token);
                continue;
            }
            var archive = stored.Archive;
            if (follow && (archive.Stock is null ? !daily : !enabled && !deferred))
                continue;
            var act = archive.Acts.Single();
            var article = new JorfArticleScope(stored.TextId, stored.ArticleId, stored.PublishedOn)
            {
                Segments = stored.Passages[1..],
                Title = act.Title,
                Path = stored.Path,
                Issuer = stored.Issuer
            };
            if (await PrepareAsync(dataSource, configuration, extraction, archive, stored.BatchId, act, article,
                    null, token, id, follow, preferred) is not { } input)
                continue;

            var replay = archive with { Acts = [], ReplacedArticles = archive.Stock is null ? [article] : null };
            var result = await JorfStock.AcceptAsync(dataSource, replay, token, prepared: [input]);
            if (result.Outcome == "accepted")
                latest = result;
            else if (result.Outcome is "superseded" or "withdrawn" && input.Permitted())
                await DocumentAdmission.FinishAsync(db, null, [id], result.Outcome, token);
        }
        return latest;
    }

    // Check under the source lock, before reading and again before acceptance.
    // Annual, recent and full stocks cover only their actual publication days.
    internal static Task<IEnumerable<(long Id, bool Pending)>> CoveringStocksAsync(
        NpgsqlConnection db, NpgsqlTransaction tx, Guid batch, long[] documents, CancellationToken token) =>
        db.QueryAsync<(long, bool)>(new CommandDefinition($"""
            SELECT article.id, live.revision IS NULL
            FROM ingestion.document article
            JOIN ingestion.batch origin ON origin.id = @batch
            CROSS JOIN LATERAL (
                {NewerStock}
            ) newer
            LEFT JOIN read_model.directory_current_revision live
              ON (live.source, live.revision) = (newer.source, newer.revision)
            WHERE article.id = ANY(@documents)
            """, new { batch, documents }, tx, cancellationToken: token));

    internal static async Task<Input?> PrepareAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, JorfSnapshot snapshot, Guid batchId, JorfAct act, JorfArticleScope article,
        HashSet<string>? accountedSelection, CancellationToken token, long? capturedId = null, bool follow = false,
        List<string>? preferred = null)
    {
        var document = snapshot.Document;
        DocumentTransfer? Find() => DocumentTransfer.Find(configuration, JorfStock.Authorizations,
            article.ArticleId, document.Sha256, publication: true);
        if (article is not { Path: { }, Segments: { Length: > 0 } segments } || Find() is not { } authorization)
            return null;

        var options = BatchOptions(configuration);
        bool Permitted()
        {
            // A reload between the raw response and normalization must not strand a reservation.
            try
            {
                return BatchOptions(configuration) == options && Find() == authorization;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        var url = "https://www.legifrance.gouv.fr/jorf/article_jo/" + article.ArticleId;
        await using var db = await dataSource.OpenConnectionAsync(token);
        DocumentApproval? approval;
        var historical = false;
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await SnapshotStore.LockSourceAsync(db, tx, JorfConnector.Source, token);
            async Task<Input?> StopAsync(long? documentId, string outcome)
            {
                if (documentId is { } id)
                {
                    await DocumentAdmission.FinishAsync(db, tx, [id], outcome, token);
                    await tx.CommitAsync(token);
                }
                return null;
            }

            var (edition, archiveVersion, keys, collected, removed, pending) = await db.QuerySingleOrDefaultAsync<(DateTime, string, string[], DateTime, bool, bool)>(
                new CommandDefinition($"""
                    SELECT b.edition_order, split_part(split_part(d.version, ':articles:', 1), ':readings:', 1),
                           array_remove(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url)
                               || d.withdrawal_aliases, NULL), d.collected_at,
                           EXISTS (SELECT FROM ingestion.jorf_removed_nominal_object r JOIN ingestion.batch newer ON newer.id = r.batch_id
                               WHERE r.object_id IN (@ArticleId, @TextId) AND newer.edition_order >= b.edition_order),
                           @follow AND b.coverage_start = DATE '1990-01-01' AND b.coverage_end = d.published_on
                               AND b.id IS DISTINCT FROM (SELECT latest.id {JorfStock.PublishedStock})
                    FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    WHERE b.id = @batchId AND b.source = 'jorf'
                      {(accountedSelection is not null ? "AND b.id = (SELECT latest.id " + JorfStock.PublishedStock + ")" : "")}
                      AND (b.coverage_start IS NOT NULL OR EXISTS (
                          SELECT FROM ingestion.nominal_article_scope s
                          WHERE (s.batch_id, s.text_id, s.article_id) = (b.id, @TextId, @ArticleId)))
                      AND (d.external_id, d.url, d.sha256) = (@ExternalId, @Url, @Sha256)
                      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                    """, new { batchId, document.ExternalId, document.Url, document.Sha256, article.ArticleId, article.TextId, follow },
                    tx, cancellationToken: token));
            if (!Permitted())
                return null;
            if (keys is null || removed)
                return await StopAsync(capturedId, removed ? "superseded" : "withdrawn");

            string[] passages = [act.Title, .. segments];
            var input = JsonSerializer.Serialize(new
            {
                Contract = "document-v1",
                RequiresPermission = true,
                Authorization = authorization.Reference,
                authorization.Destination,
                Passages = passages,
                Groups = Array.Empty<object>(),
                Aliases = keys.Concat([url, act.Url, article.ArticleId, article.TextId, document.Sha256])
                    .Distinct().Order(StringComparer.Ordinal).Select(key => "document:" + key),
                ArchiveVersion = archiveVersion,
                ArchiveSha256 = document.Sha256,
                EditionOrder = edition.ToString("s", CultureInfo.InvariantCulture),
                BatchId = batchId,
                Archive = new JorfSnapshot(document with { CollectedAt = collected.ToString("O", CultureInfo.InvariantCulture) },
                    [act with { Facts = act.Facts.Where(f => f.ArticleId == article.ArticleId).ToArray() }],
                    1, 1, snapshot.Stock, snapshot.ArchiveKey),
                article.Issuer,
                article.ArticleId,
                article.TextId,
                article.PublishedOn,
                article.Path
            });
            var external = $"{article.ArticleId}:{document.Sha256}:{archiveVersion}";
            var version = "article:" + DocumentExtraction.Digest(input);
            var digest = DocumentExtraction.Digest(JsonSerializer.Serialize(passages));
            var args = new
            {
                external,
                version,
                digest,
                document.Producer,
                act.Title,
                url,
                document.License,
                day = article.PublishedOn.ToDateTime(TimeOnly.MinValue),
                input
            };
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO ingestion.document (source, external_id, version, producer, title, url, license,
                    collected_at, published_on, sha256, analysis_input)
                VALUES ('jorf', @external, @version, @Producer, @Title, @url, @License, statement_timestamp(),
                    @day, @digest, @input::jsonb)
                ON CONFLICT (source, external_id, version, sha256) DO NOTHING
                """, args, tx, cancellationToken: token));
            approval = await db.QuerySingleOrDefaultAsync<DocumentApproval>(new CommandDefinition("""
                SELECT d.id AS "DocumentId", d.sha256 AS "Sha256", d.input_sha256 AS "InputSha256"
                FROM ingestion.available_document_reading d JOIN ingestion.document doc USING (id)
                WHERE (d.source, doc.external_id, doc.version, d.sha256) = ('jorf', @external, @version, @digest)
                  AND d.analysis_input = @input::jsonb
                """, args, tx, cancellationToken: token));
            // A changed grant or destination identifies a different capture. Only an
            // explicit new import may authorize new questions for that document.
            if (approval is null)
                return await StopAsync(capturedId, "withdrawn");
            if (capturedId is not null && approval.DocumentId != capturedId)
                return null;
            await DocumentAdmission.ScheduleAsync(db, tx, approval, token);
            if (accountedSelection is null)
            {
                var newer = (await CoveringStocksAsync(db, tx, batchId, [approval.DocumentId], token)).AsList();
                if (newer is [{ Pending: true }] || pending && newer.Count == 0)
                    return await StopAsync(approval.DocumentId, "projection-pending");
                historical = newer.Count != 0;
            }
            await tx.CommitAsync(token);
        }

        await db.CloseAsync();
        try
        {
            // A live client can outlast its configuration. Offline approvals
            // can bind archived answers but can never prepare a submission.
            var enabled = options.Enabled;
            var batch = !historical && snapshot.Stock is not null && (enabled || follow);
            var reader = authorization.Online && !historical && (follow ? enabled : !batch)
                ? extraction : new DocumentExtraction(dataSource, null);
            var priority = batch ? preferred?.ToArray() : null;
            async Task<bool> WaitingAsync((string Outcome, string? Request) stage)
            {
                if (stage.Outcome is "documented" or "normalized" or "verified" or "no-anchored-fact" or "withdrawn")
                    return false;
                if (stage is ("openai-rejected", { } requestKey) &&
                    await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                        SELECT EXISTS (SELECT FROM knowledge.enrichment_request
                            WHERE kind = 'document-facts'
                              AND (request_key, input_revision) = (substring(@requestKey FROM 9), @DocumentId)
                              AND outcome = 'openai-rejected' AND next_attempt_at IS NULL)
                        """, new { requestKey, approval.DocumentId }, cancellationToken: token)))
                    return false;
                if (authorization.Online && Permitted())
                {
                    if (batch)
                        accountedSelection?.Add(article.ArticleId);
                    if (snapshot.Stock is null && stage is ("BudgetDeferred" or OpenAiBudget.DeferredOutcome, { } waiting))
                        preferred?.Add(waiting);
                }
                return true;
            }

            var reading = await reader.ReadAsync(approval, Permitted, token, requireCurrentEdition: false, batch: batch,
                preferredRequests: priority);
            var readingPending = await WaitingAsync(reading);
            if (readingPending && historical && reading.Outcome == "transfer-pending")
                await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], "evidence-pending", token);

            var partial = false;
            async Task<string?> ReviewAsync(string kind, string? holder = null, int? passage = null, bool personal = false)
            {
                (string Outcome, string? Request) answer;
                try
                {
                    answer = await reader.ReviewAsync(approval, kind, holder, passage, Permitted, token, batch, priority, personal);
                }
                catch (HttpRequestException) when (!token.IsCancellationRequested)
                {
                    // The attempt keeps its reservation. Archived answers for other questions can still be used.
                    partial = true;
                    reader = new DocumentExtraction(dataSource, null);
                    return null;
                }
                var waiting = await WaitingAsync(answer);
                partial |= waiting;
                // A terminal refusal or abstention completes the selected article
                // without providing any evidence of silence.
                if (kind == "temporalite" && !waiting && answer.Outcome is ("no-anchored-fact" or "openai-rejected") && Permitted())
                    accountedSelection?.Add(article.ArticleId);
                return answer.Outcome == "verified" ? answer.Request : null;
            }

            var request = reading.Request;
            if (reading.Outcome == "normalized" && request is not null && Permitted())
            {
                if (await DocumentExtraction.ReconcileAsync(db, approval, request, token) != "normalized")
                    return null;
                if (JorfConnector.ReviewKind(act) is { } kind)
                {
                    var response = await db.QuerySingleOrDefaultAsync<(string Facts, string Raw, string? Proposal)>(new CommandDefinition("""
                        SELECT n.facts::text, raw.anchored_facts::text, CASE WHEN @appointment THEN a.response_json END
                        FROM knowledge.document_normalized_facts n
                        JOIN knowledge.document_analysis_attempt a ON a.id = n.attempt_id
                        JOIN knowledge.document_analysis_attempt raw ON raw.id = n.raw_attempt_id
                        WHERE (n.document_id, n.request_key) = (@DocumentId, @request)
                        """, new { approval.DocumentId, request, appointment = kind == "nomination" }, cancellationToken: token));
                    if (response.Raw is null)
                        return null;
                    await db.CloseAsync();
                    var raw = JsonSerializer.Deserialize<RawFact[]>(response.Raw)!;
                    var proposals = response.Proposal is null ? [] : DocumentExtraction.Proposals(response.Proposal, raw);
                    foreach (var (holder, passage, personal) in Mentions(response.Facts, raw, segments, proposals))
                        await ReviewAsync(kind, holder, passage, personal);
                }
            }
            else
                request = null;

            // An execution article can prove timing without naming anyone. Never
            // infer silence from an omission or send a sibling with this article.
            string? timing = null;
            if (reading.Outcome != "withdrawn" && Permitted() &&
                act.CompleteArticleIds is { Length: > 0 } articles && articles.Contains(article.ArticleId) &&
                !act.Facts.Any(f => f.EffectiveAt is not null) && articles.All(id =>
                    DocumentTransfer.Find(configuration, JorfStock.Authorizations, id, document.Sha256, publication: true)
                        is { MayPublish: true }))
            {
                partial |= readingPending;
                timing = await ReviewAsync("temporalite");
            }
            if (partial && historical)
                await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], "evidence-pending", token);
            if (request is null && timing is null)
            {
                if (!partial && reading.Outcome is "no-anchored-fact" or "openai-rejected" or "withdrawn" && Permitted())
                    await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], reading.Outcome, token);
                return null;
            }
            if (!authorization.MayPublish)
            {
                if (!partial)
                    await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], "publication-pending", token);
                return null;
            }
            return Permitted() ? new(batchId, act, article, approval, request ?? "", Permitted, partial, timing) : null;
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    // Each named occurrence is a separate question.
    // The first reading supplies no interpretation, limits or dates to the verifier.
    private static IEnumerable<(string Holder, int Passage, bool Personal)> Mentions(string facts,
        RawFact[] raw, string[] segments, List<NormalizedFact> proposals) =>
        DocumentNormalization.Check(JsonSerializer.Deserialize<NormalizedFact[]>(facts, JsonSerializerOptions.Web)!, raw)
            .Where(f => f.Titulaire is not null)
            .SelectMany(f => raw[f.N - 1].Citations
                .Where(c => c.Passage > 1 && c.Passage <= segments.Length + 1 &&
                    JorfConnector.NamesPerson(segments[c.Passage - 2], f.Titulaire!) &&
                    DocumentNormalization.Literal([c], f.Titulaire) is not null)
                .Select(c => (Holder: f.Titulaire!, c.Passage))).Distinct()
            .Select(m => (m.Holder, m.Passage, CitedAppointment.NeedsForm(proposals, raw, m.Holder, m.Passage)));

    // A heading that identifies a refusal needs the same backing as a
    // confirmation. A refusal on another line must belong to this negative fact.
    internal static bool DeniesAppointment(DecisionReview review, string[] passages, List<NormalizedFact> proposals, RawFact[] raw)
    {
        var line = passages[review.Passage - 1];
        if (review.Negation is not { } denial || !JorfConnector.OwnAppointment(line, review.Titulaire, review.Objet))
            return false;
        if (proposals.Any(f => f is { Nature: "nomination", Modalite: "nie" } && f.Titulaire == review.Titulaire &&
                !CitedAppointment.Agrees(f, review) && f.N > 0 && f.N <= raw.Length &&
                raw[f.N - 1].Citations.Any(c => c.Passage == review.Passage &&
                    DocumentNormalization.ContainsLiteral(c.Quote, review.Titulaire) &&
                    DocumentNormalization.ContainsLiteral(c.Quote, denial))))
            return false;
        return review.Preuves.Any(p => p.Quote.Contains(denial, StringComparison.Ordinal) &&
            (p.Passage == review.Passage
                ? JorfConnector.OwnAppointment(line, review.Titulaire, denial) &&
                  (review.Portee is null && review.Qualite is null || Corroborated(p))
                : !JorfConnector.NamesAnotherPerson(passages[p.Passage - 1], review.Titulaire) && Corroborated(p)));

        bool Corroborated(RawCitation refusal) => proposals.Any(f =>
        {
            if (f is not { Nature: "nomination", Modalite: "nie" } || f.Titulaire != review.Titulaire ||
                !CitedAppointment.Agrees(f, review))
                return false;
            var cited = f.Citations(raw);
            if (f.Organisme is { Length: > 0 } office)
            {
                bool Personal(RawCitation c) => c.Passage == review.Passage && DocumentNormalization.ContainsLiteral(c.Quote, office);
                if (review.Portee is { } authority
                    ? !CitedAppointment.MatchesOffice(authority, office)
                    : !JorfConnector.OwnAppointment(line, review.Titulaire, office) ||
                      !review.Preuves.Any(Personal) || !cited.Any(Personal))
                    return false;
            }
            return cited.Any(c => c.Passage == refusal.Passage && c.Quote.Contains(denial, StringComparison.Ordinal)) &&
                raw[f.N - 1].Citations.Any(c => c.Passage == review.Passage &&
                    DocumentNormalization.ContainsLiteral(c.Quote, review.Titulaire)) &&
                CitedAppointment.Shared(review, review.Qualite, cited) && CitedAppointment.Shared(review, review.Portee, cited);
        });
    }

    internal static DecisionReview? ConfirmAppointment(DecisionReview review, string line, List<NormalizedFact> labels, RawFact[] raw) =>
        JorfConnector.OwnAppointment(line, review.Titulaire, review.Objet)
            ? CitedAppointment.Confirm(review, labels.Where(f => f.Objet is null || f.Objet == review.Objet ||
                JorfConnector.OwnAppointment(line, review.Titulaire, f.Objet)), raw, line)
            : null;

    internal static async Task<Dictionary<string, JorfReading>> VerifiedAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        List<Input> prepared, Dictionary<string, Guid>? covered, List<Denial> denials,
        List<(long Document, Guid Batch, long Revision)> admittedTiming, CancellationToken token)
    {
        Dictionary<string, JorfReading> readings = new(StringComparer.Ordinal);
        var byId = prepared.ToDictionary(i => i.Approval.DocumentId);
        var rows = await db.QueryAsync<(long Id, Guid Binding, string Raw, string Facts, string[] Existing, string? Proposal)>(new CommandDefinition("""
            SET LOCAL jit = off;
            SELECT i.id, answer.*
            FROM unnest(@ids, @digests, @inputs, @requests) i(id, digest, input, request)
            CROSS JOIN LATERAL (
                SELECT b.binding_id, raw.anchored_facts::text, n.facts::text,
                       ARRAY(SELECT o.external_id || coalesce(d.review_binding_id::text, '') FROM ingestion.nominal_decision_observation d
                             JOIN ingestion.observation o ON o.id = d.observation_id
                             WHERE @stock AND d.analysis_binding_id = b.binding_id),
                       CASE WHEN i.id = ANY(@appointments) THEN a.response_json END
                FROM knowledge.document_normalized_facts n
                JOIN knowledge.document_analysis_binding b ON (b.input_document_id, b.request_key, b.attempt_id) =
                    (n.document_id, n.request_key, n.attempt_id)
                JOIN knowledge.document_analysis_attempt a ON a.id = n.attempt_id
                JOIN knowledge.document_analysis_attempt raw ON raw.id = n.raw_attempt_id
                JOIN knowledge.document_analysis_binding parent ON parent.input_document_id = n.document_id
                  AND parent.attempt_id = raw.id AND parent.withdrawn_at IS NULL
                JOIN knowledge.enrichment_request extraction ON extraction.kind = 'document-facts'
                  AND (extraction.request_key, extraction.input_revision, extraction.documentary_generation) =
                      (substring(parent.request_key FROM 9), n.document_id, 0)
                  AND extraction.outcome = 'documented'
                JOIN knowledge.enrichment_request q ON q.kind = 'document-facts'
                  AND (q.request_key, q.input_revision, q.documentary_generation) =
                      (substring(n.request_key FROM 9), n.document_id, @Generation)
                WHERE (n.document_id, n.sha256, n.input_sha256, n.request_key) = (i.id, i.digest, i.input, i.request)
                  AND b.kind = 'jorf' AND b.withdrawn_at IS NULL AND b.reconciliation IS NOT NULL
                  AND a.conversion_generation = @Generation AND q.outcome = 'normalized'
                FOR SHARE OF b, q, a, raw, parent, extraction
            ) answer
            """, new
        {
            stock = covered is not null,
            appointments = prepared.Where(i => JorfConnector.ReviewKind(i.Act) == "nomination").Select(i => i.Approval.DocumentId).ToArray(),
            ids = prepared.Select(i => i.Approval.DocumentId).ToArray(),
            digests = prepared.Select(i => i.Approval.Sha256).ToArray(),
            inputs = prepared.Select(i => i.Approval.InputSha256).ToArray(),
            requests = prepared.Select(i => i.Request).ToArray(),
            DocumentNormalization.Generation
        }, tx, cancellationToken: token));
        var reviews = (await db.QueryAsync<(string Request, Guid Binding, string Answer, int Generation, long Document)>(new CommandDefinition("""
            SELECT b.request_key, b.binding_id, a.anchored_facts::text, a.conversion_generation, b.input_document_id
            FROM knowledge.document_analysis_binding b
            JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
            JOIN knowledge.enrichment_request q ON q.kind = 'document-facts'
              AND (q.input_revision, q.request_key) = (b.input_document_id, substring(b.request_key FROM 9))
            WHERE b.input_document_id = ANY(@ids) AND b.kind = 'jorf' AND b.withdrawn_at IS NULL
              AND a.contract_version = @Contract AND a.status = 'response_received' AND a.payload_redacted_at IS NULL
              AND a.model = @Model AND a.request_sha256 = encode(sha256(convert_to(a.request_json, 'UTF8')), 'hex')
              AND a.conversion_generation = q.documentary_generation AND q.outcome = 'verified'
            FOR SHARE OF b, a, q
            """, new
        {
            ids = prepared.Where(i => i.Timing is not null || JorfConnector.ReviewKind(i.Act) is not null)
                .Select(i => i.Approval.DocumentId).ToArray(),
            DecisionReview.Contract,
            LunaResponses.Model
        }, tx, cancellationToken: token))).ToDictionary(r => r.Request);
        bool ReviewedTiming(Input item)
        {
            if (item.Timing is null || item.Timing != DocumentExtraction.ReviewRequest(item.Approval, "temporalite") ||
                !reviews.TryGetValue(item.Timing, out var answer) || answer.Document != item.Approval.DocumentId ||
                answer.Generation != DecisionReview.Question("temporalite").Generation ||
                item.Act.CompleteArticleIds is not { Length: > 0 } ids || !ids.Contains(item.Article.ArticleId) ||
                item.Act.JorfText != item.Article.TextId || item.Act.Title != item.Article.Title || !item.Permitted())
                return false;
            string[] passages = [item.Act.Title, .. item.Article.Segments!];
            return DocumentExtraction.Digest(JsonSerializer.Serialize(passages)) == item.Approval.Sha256 &&
                JsonSerializer.Deserialize<TimingReview[]>(answer.Answer, JsonSerializerOptions.Web) is [var review] &&
                review.Anchored(passages);
        }
        var timing = prepared.Where(ReviewedTiming)
            .Select(i => new
            {
                document = i.Approval.DocumentId,
                batch = i.BatchId,
                text = i.Article.TextId,
                article = i.Article.ArticleId,
                day = i.Article.PublishedOn,
                articles = i.Act.CompleteArticleIds,
                binding = reviews[i.Timing!].Binding
            }).ToArray();
        if (timing.Length > 0)
            admittedTiming.AddRange(await db.QueryAsync<(long, Guid, long)>(new CommandDefinition("""
                INSERT INTO ingestion.nominal_text_scope AS existing (batch_id, text_id, published_on, act_articles)
                SELECT DISTINCT batch, text, day, articles
                FROM json_to_recordset(@timing::json) item(batch uuid, text text, day date, articles text[])
                ON CONFLICT (batch_id, text_id) DO UPDATE SET act_articles = EXCLUDED.act_articles
                    WHERE existing.act_articles IS NULL;

                INSERT INTO ingestion.nominal_article_scope AS existing
                    (batch_id, text_id, article_id, published_on, timing_reviews)
                SELECT batch, text, article, day, ARRAY[binding]
                FROM json_to_recordset(@timing::json) item(batch uuid, text text, article text, day date,
                                                           articles text[], binding uuid)
                JOIN ingestion.nominal_text_scope scope ON (scope.batch_id, scope.text_id, scope.act_articles) = (batch, text, articles)
                ON CONFLICT (batch_id, text_id, article_id) DO UPDATE
                    SET timing_reviews = existing.timing_reviews || EXCLUDED.timing_reviews
                    WHERE NOT existing.timing_reviews @> EXCLUDED.timing_reviews;

                SELECT item.document, batch.id, batch.revision
                FROM json_to_recordset(@timing::json) item(document bigint, batch uuid, text text, article text, articles text[], binding uuid)
                JOIN ingestion.nominal_text_scope scope ON (scope.batch_id, scope.text_id, scope.act_articles) =
                    (item.batch, item.text, item.articles)
                JOIN ingestion.nominal_article_scope part ON (part.batch_id, part.text_id, part.article_id) =
                    (item.batch, item.text, item.article) AND item.binding = ANY(part.timing_reviews)
                JOIN ingestion.batch batch ON batch.id = item.batch
                """, new { timing = JsonSerializer.Serialize(timing) }, tx, cancellationToken: token)));
        var owners = (await db.QueryAsync<(string Key, string Name)>(new CommandDefinition("""
            SELECT DISTINCT ON (n.person_key) n.person_key, btrim(concat_ws(' ', p.given_name, p.family_name))
            FROM ingestion.nominal_decision_observation n
            JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (n.batch_id, n.person_key)
            WHERE n.article_id = ANY(@articles) AND n.decision_kind IN ('delegation_signature', 'maintien_detachement', 'nomination')
            ORDER BY n.person_key, n.observation_id
            """, new { articles = prepared.Select(i => i.Article.ArticleId).ToArray() }, tx, cancellationToken: token)))
            .ToDictionary(p => p.Key, p => p.Name);
        foreach (var row in rows)
        {
            var item = byId[row.Id];
            if (!item.Permitted())
                continue;
            var raw = JsonSerializer.Deserialize<RawFact[]>(row.Raw)!;
            void Add(JorfFact decision, Guid? review = null, string? assignment = null)
            {
                if (row.Existing.Contains("jorf:decision:" + decision.Id + review?.ToString("D")))
                    covered!.TryAdd(decision.ArticleId, row.Binding);
                else
                    readings.TryAdd(decision.Id, new(row.Binding, item.Act with { Facts = [decision] }, decision, null, review, assignment));
            }

            var article = item.Article;
            var kind = JorfConnector.ReviewKind(item.Act);
            if (kind is not null)
            {
                string[] passages = [item.Act.Title, .. article.Segments!];
                if (item.Act.JorfText != article.TextId || item.Act.Title != article.Title ||
                    DocumentExtraction.Digest(JsonSerializer.Serialize(passages)) != item.Approval.Sha256)
                    continue;
                var appointment = kind == "nomination";
                var labels = row.Proposal is null ? [] : DocumentExtraction.Proposals(row.Proposal, raw);
                foreach (var (holder, passage, personal) in Mentions(row.Facts, raw, article.Segments!, labels))
                {
                    var key = DocumentExtraction.ReviewRequest(item.Approval, kind, holder, passage, personal: personal);
                    if (!reviews.TryGetValue(key, out var answer) || answer.Generation != DecisionReview.Question(kind, personal).Generation ||
                        JsonSerializer.Deserialize<DecisionReview[]>(answer.Answer, JsonSerializerOptions.Web) is not [var review] ||
                        !review.Anchored(passages, holder, passage, appointment) || review.Verdict == "unknown")
                        continue;

                    var index = passage - 2;
                    var locator = JorfConnector.ArticleLocator(article.Path!, article.ArticleId, index);
                    if (review.Verdict == "contradicted")
                    {
                        if (appointment && !DeniesAppointment(review, passages, labels, raw))
                            continue;
                        var clause = JorfConnector.CabinetLine(passages[passage - 1]);
                        // Keep independent refusals of the same personal clause. Appointment
                        // headings, unlike paragraph numbers, survive a partial rereading.
                        var at = !appointment && article.Segments!.Count(s => JorfConnector.CabinetLine(s) == clause) > 1
                            ? locator.Split(" :: ")[^1] : "";
                        var proof = kind + ":" + DocumentExtraction.Digest(holder + "\n" + clause + at);
                        denials.Add(new(item.BatchId, article.TextId, article.ArticleId, article.PublishedOn,
                            appointment ? proof + ":" + answer.Binding : proof, answer.Binding));
                        continue;
                    }
                    string? assignment = null;
                    if (appointment)
                    {
                        if (ConfirmAppointment(review, passages[passage - 1], labels, raw) is not { } supported)
                            continue;
                        if (review.Objet != supported.Objet && supported.Objet is { } component)
                            assignment = JorfConnector.CabinetLine(component);
                        // A cited cross-reference can span headings omitted by normalization.
                        // Preserve that chain without importing a neighbour's clause.
                        if (supported.Date is not null && supported.References is { Length: > 0 })
                            supported = supported with
                            {
                                Preuves = review.Preuves.Where(p => supported.Preuves.Contains(p) ||
                                    !JorfConnector.NamesAnotherPerson(passages[p.Passage - 1], holder)).ToArray()
                            };
                        review = supported;
                    }
                    var cited = review.Preuves.Where(c => c.Passage > 1).Select(c => c.Passage - 2).ToArray();
                    var decision = JorfConnector.ReviewedDecision(article, index, holder,
                        review.Date?.Valeur is { Length: 10 } day ? day : null, cited, owners, review.Fonction);
                    var original = item.Act.Facts.FirstOrDefault(f => f.Kind == decision.Kind && f.Locator == locator &&
                        JorfAppointmentEvidence.SameName(f.PersonName, holder));
                    if (original is not null)
                        decision = decision with { Id = original.Id };
                    Add(decision, answer.Binding, assignment);
                }
                if (!appointment)
                    continue;
            }

            var proposals = JsonSerializer.Deserialize<NormalizedFact[]>(row.Facts, JsonSerializerOptions.Web)!;
            foreach (var fact in DocumentNormalization.Check(proposals, raw))
                // The appointment question does not cover explicit ends of office in the same act.
                if ((kind is null || fact.Nature == "fin_fonctions") &&
                    Verify(item.Act, item.Article, fact, raw, owners) is { } decision)
                    Add(decision);
        }
        return readings;
    }

    private static JorfFact? Verify(JorfAct act, JorfArticleScope article, NormalizedFact proposal, RawFact[] raw,
        IReadOnlyDictionary<string, string> owners)
    {
        if (proposal is not { Modalite: "affirme", Nature: { } nature, Titulaire: { } holder } ||
            article.Segments is not { } lines || article.Path is null ||
            article.TextId != act.JorfText || article.Title != act.Title)
            return null;

        var citations = proposal.Citations(raw);
        if (citations.Any(c => c.Passage < 1 || c.Passage > lines.Length + 1 ||
            !(c.Passage == 1 ? act.Title : lines[c.Passage - 2]).Contains(c.Quote, StringComparison.Ordinal)))
            return null;

        var appointment = nature is "nomination" or "fin_fonctions";
        var direct = raw[proposal.N - 1].Citations.Where(c => c.Passage > 1 &&
            DocumentNormalization.Literal([c], holder) is not null &&
            (!appointment || DocumentNormalization.Literal([c], proposal.Fonction) is not null))
            .Select(c => c.Passage - 2).Distinct().ToArray();
        if (direct is not [var index])
            return null;

        if (!appointment)
        {
            var measure = JorfConnector.CitedSecondment(article, index, holder, nature, proposal.Date?.Valeur,
                citations.Select(c => (c.Passage - 2, c.Quote)).ToArray(), owners);
            return measure is null || act.Facts.Any(f => f.Kind == measure.Kind && f.Locator == measure.Locator &&
                JorfAppointmentEvidence.SameName(f.PersonName, holder)) ? null : measure;
        }
        if (proposal.Fonction is not { } role)
            return null;

        var statement = JorfConnector.CabinetLine(lines[index]);
        var locator = JorfConnector.ArticleLocator(article.Path, article.ArticleId, index);
        var original = act.Facts.FirstOrDefault(f => f.ArticleId == article.ArticleId &&
            f.Locator == locator && f.Excerpt == statement && f.Kind == proposal.Nature &&
            JorfAppointmentEvidence.SameName(f.PersonName, holder));
        if (original is not null)
        {
            if (original.ExtractedRoleTitle is not null || !MatchesSuffix(statement, holder, role))
                return null;
            return original with { ExtractedRoleTitle = role, Cabinet = null };
        }

        var candidate = JorfConnector.CitedDecision(article, index, proposal.Nature, holder, role, proposal.Organisme,
            proposal.Date?.Valeur, citations.Select(c => c.Passage - 2).ToHashSet());
        return candidate is not null && article.Issuer is { } issuer && act.SignedAt is { } signed
            ? issuer.Attest(candidate, act.JorfText, act.Title, article.PublishedOn,
                DateOnly.ParseExact(signed, "yyyy-MM-dd", CultureInfo.InvariantCulture))
            : candidate;
    }

    private static bool MatchesSuffix(string statement, string holder, string role)
    {
        var index = statement.IndexOf(holder, StringComparison.Ordinal);
        return index >= 0 && statement[(index + holder.Length)..].Trim(' ', ',', '.', ':') == role;
    }
}
