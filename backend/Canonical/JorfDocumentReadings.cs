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
        string Request, Func<bool> Permitted);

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

    internal static async Task<SnapshotResult?> FollowBatchesAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, CancellationToken token)
    {
        async Task<HashSet<Guid>> Allowed(NpgsqlConnection db, Guid[] attempts, CancellationToken cancel)
        {
            var active = await db.QueryAsync<(Guid Id, string Article, string Sha256, string Reference, string Destination)>(new CommandDefinition($"""
                SELECT b.attempt_id, d.analysis_input ->> 'ArticleId', source.sha256, d.analysis_input ->> 'Authorization',
                       d.analysis_input ->> 'Destination'
                FROM knowledge.document_analysis_binding b
                JOIN knowledge.document_analysis_attempt a ON a.id = b.attempt_id
                JOIN ingestion.available_document_reading d ON d.id = b.input_document_id
                JOIN ingestion.document article ON article.id = d.id
                JOIN ingestion.batch origin ON origin.id = (d.analysis_input ->> 'BatchId')::uuid
                JOIN ingestion.document source ON source.id = origin.document_id
                JOIN knowledge.enrichment_request q ON q.input_revision = d.id AND q.kind = 'document-facts'
                    AND b.request_key = 'reading:' || q.request_key AND q.continuation = b.attempt_id::text
                WHERE b.attempt_id = ANY(@attempts) AND b.withdrawn_at IS NULL AND a.payload_redacted_at IS NULL
                  AND d.source = 'jorf' AND origin.source = d.source AND origin.coverage_start IS NOT NULL
                  AND d.analysis_input -> 'Archive' ->> 'Stock' IS NOT NULL
                  AND source.sha256 = d.analysis_input ->> 'ArchiveSha256'
                  AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = source.id)
                  AND NOT EXISTS ({NewerStock})
                  AND (origin.coverage_start <> DATE '1990-01-01' OR origin.coverage_end <> source.published_on
                       OR origin.id = (SELECT latest.id {JorfStock.PublishedStock}))
                  AND a.batch_project_id = d.analysis_input ->> 'Destination'
                  AND (a.raw_attempt_id IS NULL OR EXISTS (SELECT FROM knowledge.document_raw_facts r
                      WHERE (r.input_document_id, r.id, r.facts_sha256) = (d.id, a.raw_attempt_id, a.raw_facts_sha256)))
                """, new { attempts }, cancellationToken: cancel));
            return active.Where(item =>
            {
                var right = DocumentTransfer.Find(configuration, JorfStock.Authorizations, item.Article, item.Sha256, publication: true);
                return right is { Online: true } && right.Reference == item.Reference && right.Destination == item.Destination;
            }).Select(item => item.Id).ToHashSet();
        }

        // Stopping new submissions must not strand paid lines or remote files.
        var submit = configuration.GetValue<bool>(BatchStock);
        await extraction.FollowAsync(Allowed, submit, token);
        var ids = configuration.GetSection(JorfStock.Authorizations).GetChildren()
            .Select(item => item["Id"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
            return null;

        if (submit && configuration.GetValue("Sync:Enabled", true) && configuration.GetValue("Sync:Sources:jorf", true))
        {
            await using var db = dataSource.CreateConnection();
            if (await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS (SELECT FROM ingestion.pending_jorf_daily_issues(@MappingRevision) WHERE first_check)
                """, new { JorfStock.MappingRevision }, cancellationToken: token)))
                return null;
        }
        return await ResumeAsync(dataSource, configuration, extraction, ids, token, follow: true);
    }

    internal static async Task<SnapshotResult?> ResumeAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, HashSet<string> articles, CancellationToken token, bool follow = false)
    {
        await using var db = dataSource.CreateConnection();
        var enabled = configuration.GetValue<bool>(BatchStock);
        var daily = enabled && configuration.GetValue("Sync:Enabled", true) && configuration.GetValue("Sync:Sources:jorf", true);
        var grants = configuration.GetSection(JorfStock.Authorizations).GetChildren()
            .Where(item => item["Id"] is { } id && articles.Contains(id)).ToArray();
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
        HashSet<string>? pendingSelection, CancellationToken token, long? capturedId = null, bool follow = false,
        List<string>? preferred = null)
    {
        var document = snapshot.Document;
        DocumentTransfer? Find() => DocumentTransfer.Find(configuration, JorfStock.Authorizations,
            article.ArticleId, document.Sha256, publication: true);
        if (article is not { Path: { }, Segments: { Length: > 0 } segments } || Find() is not { } authorization)
            return null;

        bool Permitted() => Find() == authorization;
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
                      {(pendingSelection is not null ? "AND b.id = (SELECT latest.id " + JorfStock.PublishedStock + ")" : "")}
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
            if (pendingSelection is null)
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
            var enabled = configuration.GetValue<bool>(BatchStock);
            var batch = !historical && snapshot.Stock is not null && (enabled || follow);
            var reader = authorization.Online && !historical && (follow ? enabled : !batch)
                ? extraction : new DocumentExtraction(dataSource, null);
            var reading = await reader.ReadAsync(approval, Permitted, token, requireCurrentEdition: false, batch: batch,
                preferredRequests: batch && preferred is { Count: > 0 } ? [.. preferred] : null);
            if (authorization.Online && Permitted())
            {
                if (batch && reading.Outcome is "batch-pending" or "BatchPending" or "pending" or OpenAiBudget.DeferredOutcome)
                    pendingSelection?.Add(article.ArticleId);
                if (snapshot.Stock is null && reading is ("BudgetDeferred" or OpenAiBudget.DeferredOutcome, { } waiting))
                    preferred?.Add(waiting);
            }
            if (historical && reading.Outcome == "transfer-pending")
                await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], "evidence-pending", token);
            if (reading.Outcome is "no-anchored-fact" or "openai-rejected" or "withdrawn" && Permitted())
                await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], reading.Outcome, token);
            if (reading is not ("normalized", { } request) || !Permitted() ||
                await DocumentExtraction.ReconcileAsync(db, approval, request, token) != "normalized")
                return null;
            if (!authorization.MayPublish)
            {
                await DocumentAdmission.FinishAsync(db, null, [approval.DocumentId], "publication-pending", token);
                return null;
            }
            return new(batchId, act, article, approval, request, Permitted);
        }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static async Task<Dictionary<string, JorfReading>> VerifiedAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        List<Input> prepared, Dictionary<string, Guid>? covered, CancellationToken token)
    {
        Dictionary<string, JorfReading> readings = new(StringComparer.Ordinal);
        var byId = prepared.ToDictionary(i => i.Approval.DocumentId);
        var rows = await db.QueryAsync<(long Id, Guid Binding, string Raw, string Facts, string[] Existing)>(new CommandDefinition("""
            SET LOCAL jit = off;
            SELECT i.id, answer.*
            FROM unnest(@ids, @digests, @inputs, @requests) i(id, digest, input, request)
            CROSS JOIN LATERAL (
                SELECT b.binding_id, raw.anchored_facts::text, n.facts::text,
                       ARRAY(SELECT o.external_id FROM ingestion.nominal_decision_observation d
                             JOIN ingestion.observation o ON o.id = d.observation_id
                             WHERE @stock AND d.analysis_binding_id = b.binding_id)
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
            ids = prepared.Select(i => i.Approval.DocumentId).ToArray(),
            digests = prepared.Select(i => i.Approval.Sha256).ToArray(),
            inputs = prepared.Select(i => i.Approval.InputSha256).ToArray(),
            requests = prepared.Select(i => i.Request).ToArray(),
            DocumentNormalization.Generation
        }, tx, cancellationToken: token));
        var owners = (await db.QueryAsync<(string Key, string Name)>(new CommandDefinition("""
            SELECT DISTINCT ON (n.person_key) n.person_key, btrim(concat_ws(' ', p.given_name, p.family_name))
            FROM ingestion.nominal_decision_observation n
            JOIN ingestion.person_observation p ON (p.batch_id, p.source_entity_id) = (n.batch_id, n.person_key)
            WHERE n.article_id = ANY(@articles) AND n.decision_kind IN ('delegation_signature', 'maintien_detachement')
            ORDER BY n.person_key, n.observation_id
            """, new { articles = prepared.Select(i => i.Article.ArticleId).ToArray() }, tx, cancellationToken: token)))
            .ToDictionary(p => p.Key, p => p.Name);
        foreach (var row in rows)
        {
            var item = byId[row.Id];
            if (!item.Permitted())
                continue;
            var raw = JsonSerializer.Deserialize<RawFact[]>(row.Raw)!;
            var proposals = JsonSerializer.Deserialize<NormalizedFact[]>(row.Facts, JsonSerializerOptions.Web)!;
            foreach (var fact in DocumentNormalization.Check(proposals, raw))
            {
                // A direct replay can combine several articles received at different times.
                // Keep one observation per decision and binding, regardless of transport.
                if (Verify(item.Act, item.Article, fact, raw, owners) is not { } decision)
                    continue;
                if (row.Existing.Contains("jorf:decision:" + decision.Id))
                    covered!.TryAdd(decision.ArticleId, row.Binding);
                else
                    readings.TryAdd(decision.Id, new(row.Binding, item.Act with { Facts = [decision] }, decision, null));
            }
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
            var measure = JorfConnector.CitedMeasure(article, index, holder, nature, proposal.Date?.Valeur,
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
