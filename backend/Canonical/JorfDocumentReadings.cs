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

    internal static async Task<SnapshotResult?> ResumeAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, HashSet<string> articles, CancellationToken token)
    {
        await using var db = dataSource.CreateConnection();
        var publicIds = configuration.GetSection(JorfStock.Authorizations).GetChildren()
            .Where(item => bool.TryParse(item["MayPublish"], out var publish) && publish)
            .Select(item => item["Id"]).OfType<string>().ToArray();
        var due = await db.QueryAsync<(long Id, string? Json)>(new CommandDefinition("""
            SELECT d.id, d.analysis_input::text
            FROM knowledge.enrichment_request work
            JOIN ingestion.document d ON d.id = work.input_revision
            WHERE work.kind = 'document-admission' AND d.source = 'jorf'
              AND (work.next_attempt_at IS NOT NULL OR work.outcome = 'publication-pending')
              AND (d.analysis_input IS NULL OR
                d.analysis_input ->> 'ArticleId' = ANY(@ids)
                AND (work.next_attempt_at <= statement_timestamp() OR
                     work.outcome = 'publication-pending' AND d.analysis_input ->> 'ArticleId' = ANY(@publicIds))
                AND NOT EXISTS (
                    SELECT FROM knowledge.enrichment_request q
                    WHERE q.kind = 'document-facts' AND q.input_revision = d.id
                      AND (q.lease_expires_at > statement_timestamp()
                           OR q.next_attempt_at > statement_timestamp() AND q.analysis_budget_wait_usd IS NULL
                           OR EXISTS (SELECT FROM knowledge.document_analysis_attempt a
                               WHERE a.id = CASE WHEN pg_input_is_valid(q.continuation, 'uuid') THEN q.continuation::uuid END
                                 AND a.status IN ('submission_started', 'outcome_unknown')))))
            ORDER BY d.id
            """, new { ids = articles.ToArray(), publicIds }, cancellationToken: token));
        SnapshotResult? latest = null;
        foreach (var (id, json) in due)
        {
            if (json is null)
            {
                await FinishAsync(db, null, [id], "withdrawn", token);
                continue;
            }
            var stored = JsonSerializer.Deserialize<Capture>(json)!;
            var archive = stored.Archive;
            var act = archive.Acts.Single();
            var article = new JorfArticleScope(stored.TextId, stored.ArticleId, stored.PublishedOn)
            {
                Segments = stored.Passages[1..],
                Title = act.Title,
                Path = stored.Path,
                Issuer = stored.Issuer
            };
            var full = archive.Stock is { } stock && stock.Start == new DateOnly(1990, 1, 1) &&
                stock.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == archive.Document.PublishedAt;
            if (await PrepareAsync(dataSource, configuration, extraction, archive, stored.BatchId, act, article,
                    full, token, id) is not { } input)
                continue;

            var replay = archive with { Acts = [], ReplacedArticles = archive.Stock is null ? [article] : null };
            var result = await JorfStock.AcceptAsync(dataSource, replay, token, prepared: [input]);
            if (result.Outcome == "accepted")
                latest = result;
            else if (result.Outcome is "superseded" or "withdrawn" && input.Permitted())
                await FinishAsync(db, null, [id], result.Outcome, token);
        }
        return latest;
    }

    internal static Task FinishAsync(NpgsqlConnection db, NpgsqlTransaction? tx, long[] ids, string outcome,
        CancellationToken token, Guid? eventId = null) =>
        db.ExecuteAsync(new CommandDefinition("""
            UPDATE knowledge.enrichment_request work
            SET outcome = @outcome, admission_event_id = @eventId, next_attempt_at = NULL
            WHERE kind = 'document-admission' AND request_key = ANY(@keys) AND admission_event_id IS NULL
              AND (@outcome <> 'openai-rejected' OR NOT EXISTS (
                  SELECT FROM knowledge.enrichment_request q WHERE q.kind = 'document-facts'
                    AND q.input_revision = work.input_revision AND q.next_attempt_at IS NOT NULL))
            """, new { keys = ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray(), outcome, eventId },
            tx, cancellationToken: token));

    internal static async Task<Input?> PrepareAsync(NpgsqlDataSource dataSource, IConfiguration configuration,
        DocumentExtraction extraction, JorfSnapshot snapshot, Guid batchId, JorfAct act, JorfArticleScope article,
        bool selection, CancellationToken token, long? capturedId = null)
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
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await SnapshotStore.LockSourceAsync(db, tx, JorfConnector.Source, token);
            var (edition, archiveVersion, keys, collected) = await db.QuerySingleOrDefaultAsync<(DateTime, string, string[], DateTime)>(
                new CommandDefinition($"""
                    SELECT b.edition_order, split_part(split_part(d.version, ':articles:', 1), ':readings:', 1),
                           array_remove(ingestion.edition_keys(d.source, d.external_id, d.version, d.sha256, d.url)
                               || d.withdrawal_aliases, NULL), d.collected_at
                    FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    WHERE b.id = @batchId AND b.source = 'jorf'
                      {(selection ? "AND b.id = (SELECT latest.id " + JorfStock.PublishedStock + ")" : "")}
                      AND (d.external_id, d.url, d.sha256) = (@ExternalId, @Url, @Sha256)
                      AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                      AND NOT EXISTS (
                          SELECT FROM ingestion.jorf_removed_nominal_object r JOIN ingestion.batch newer ON newer.id = r.batch_id
                          WHERE r.object_id IN (@ArticleId, @TextId) AND newer.edition_order >= b.edition_order)
                    """, new { batchId, document.ExternalId, document.Url, document.Sha256, article.ArticleId, article.TextId },
                    tx, cancellationToken: token));
            if (keys is null || !Permitted())
                return null;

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
            if (approval is null || capturedId is not null && approval.DocumentId != capturedId)
                return null;
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO knowledge.enrichment_request(kind, request_key, input_revision, priority)
                VALUES ('document-admission', @DocumentId::text, @DocumentId, 1)
                ON CONFLICT DO NOTHING
                """, approval, tx, cancellationToken: token));
            await tx.CommitAsync(token);
        }

        await db.CloseAsync();
        try
        {
            // A live client can outlast its configuration. Offline approvals
            // can bind archived answers but can never prepare a submission.
            var reader = authorization.Online ? extraction : new DocumentExtraction(dataSource, null);
            var reading = await reader.ReadAsync(approval, Permitted, token, requireCurrentEdition: false);
            if (reading.Outcome is "no-anchored-fact" or "openai-rejected")
                await FinishAsync(db, null, [approval.DocumentId], reading.Outcome, token);
            if (reading is not ("normalized", { } request) || !Permitted() ||
                await DocumentExtraction.ReconcileAsync(db, approval, request, token) != "normalized")
                return null;
            if (!authorization.MayPublish)
            {
                await FinishAsync(db, null, [approval.DocumentId], "publication-pending", token);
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
        List<Input> prepared, CancellationToken token)
    {
        Dictionary<string, JorfReading> readings = new(StringComparer.Ordinal);
        var byId = prepared.ToDictionary(i => i.Approval.DocumentId);
        var rows = await db.QueryAsync<(long Id, Guid Binding, string Raw, string Facts)>(new CommandDefinition("""
            SET LOCAL jit = off;
            SELECT i.id, answer.*
            FROM unnest(@ids, @digests, @inputs, @requests) i(id, digest, input, request)
            CROSS JOIN LATERAL (
                SELECT b.binding_id, raw.anchored_facts::text, n.facts::text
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
            ids = prepared.Select(i => i.Approval.DocumentId).ToArray(),
            digests = prepared.Select(i => i.Approval.Sha256).ToArray(),
            inputs = prepared.Select(i => i.Approval.InputSha256).ToArray(),
            requests = prepared.Select(i => i.Request).ToArray(),
            DocumentNormalization.Generation
        }, tx, cancellationToken: token));
        foreach (var row in rows)
        {
            var item = byId[row.Id];
            if (!item.Permitted())
                continue;
            var raw = JsonSerializer.Deserialize<RawFact[]>(row.Raw)!;
            var proposals = JsonSerializer.Deserialize<NormalizedFact[]>(row.Facts, JsonSerializerOptions.Web)!;
            foreach (var fact in DocumentNormalization.Check(proposals, raw))
            {
                if (Verify(item.Act, item.Article, fact, raw) is { } decision)
                    readings.TryAdd(decision.Id, new(row.Binding, item.Act with { Facts = [decision] }, decision, null));
            }
        }
        return readings;
    }

    private static JorfFact? Verify(JorfAct act, JorfArticleScope article, NormalizedFact proposal, RawFact[] raw)
    {
        if (proposal is not
            {
                Modalite: "affirme", Nature: "nomination" or "fin_fonctions", Titulaire: { } holder,
                Fonction: { } role
            } || article.Segments is not { } lines || article.Path is null ||
            article.TextId != act.JorfText || article.Title != act.Title)
            return null;

        var citations = proposal.Citations(raw);
        if (citations.Any(c => c.Passage < 1 || c.Passage > lines.Length + 1 ||
            !(c.Passage == 1 ? act.Title : lines[c.Passage - 2]).Contains(c.Quote, StringComparison.Ordinal)))
            return null;

        var direct = raw[proposal.N - 1].Citations.Where(c => c.Passage > 1 &&
            DocumentNormalization.Literal([c], holder) is not null && DocumentNormalization.Literal([c], role) is not null)
            .Select(c => c.Passage - 2).Distinct().ToArray();
        if (direct is not [var index])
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
