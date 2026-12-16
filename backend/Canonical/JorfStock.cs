using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Canonical.Ingestion;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record JorfDecision(ObservationEvidence Evidence, string PersonKey, JorfAct Act, JorfFact Fact)
    : Observation(Evidence);

internal sealed class JorfStock(NpgsqlDataSource dataSource, JorfConnector connector, JorfCatalogueReader catalogue)
{
    internal const string MappingVersion = "rules:36:stock";

    public async Task<SnapshotResult> ImportAsync(string? selector, CancellationToken token)
    {
        if (selector is null or "auto")
        {
            var latest = (await catalogue.ReadAsync(token)).LatestStock;
            SnapshotResult? current;
            await using (var db = await dataSource.OpenConnectionAsync(token))
                current = await db.QuerySingleOrDefaultAsync<SnapshotResult>(new CommandDefinition($"""
                    SELECT latest.id AS "BatchId", latest.revision AS "Revision",
                           CASE WHEN EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                                THEN 'withdrawn' ELSE 'unchanged' END AS "Outcome", 0 AS "Observations"
                    {LatestFullStock}
                    WHERE d.external_id = @latest AND starts_with(d.version, @MappingVersion)
                    """, new { latest, MappingVersion }, cancellationToken: token));
            if (current is not null)
                return current;
            return await AcceptAsync(dataSource, await connector.ReadFullStockAsync(token, latest), token);
        }

        if (JorfConnector.ReadStockArticleSelection(selector) is { } articles)
        {
            string? filename;
            await using (var db = await dataSource.OpenConnectionAsync(token))
                filename = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                PublishedStock, cancellationToken: token));
            if (filename is null)
                throw new InvalidDataException("Aucun stock intégral publié pour relire ces articles.");
            return await AcceptAsync(dataSource, await connector.ReadFullStockAsync(token, filename), token, articles);
        }
        return await AcceptAsync(dataSource, await connector.ReadAsync(selector, token), token);
    }

    private const string LatestFullStock = """
        FROM (
            SELECT b.id, b.document_id, b.source, b.revision
            FROM ingestion.batch b JOIN ingestion.document edition ON edition.id = b.document_id
            WHERE b.source = 'jorf' AND b.coverage_start = DATE '1990-01-01' AND b.coverage_end = edition.published_on
            ORDER BY b.edition_order DESC, b.revision DESC LIMIT 1
        ) latest
        JOIN ingestion.document d ON d.id = latest.document_id
        """;

    private const string PublishedStock = "SELECT d.external_id, d.sha256 " + LatestFullStock + "\n" + """
        JOIN read_model.directory_current_revision live ON (live.source, live.revision) = (latest.source, latest.revision)
        WHERE NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
        """;

    internal static async Task<SnapshotResult> AcceptAsync(NpgsqlDataSource dataSource, JorfSnapshot snapshot,
        CancellationToken token, string[]? articles = null)
    {
        var document = snapshot.Document;
        if (snapshot.Stock is not { } window || snapshot.Texts <= 0 || snapshot.Articles <= 0 ||
            !JorfConnector.TryStockEditionOrder(document.ExternalId, out var edition) ||
            window.End > DateOnly.FromDateTime(edition) || window.Start > window.End)
            throw new InvalidDataException("Le stock JORF est incomplet ou sa période est invalide.");

        var selected = articles?.ToHashSet(StringComparer.Ordinal);
        var observations = Decisions(snapshot, selected, token);
        if (observations.Count == 0)
            throw new InvalidDataException("Aucune mesure nominative vérifiable dans le stock.");

        var version = MappingVersion + window.Selector["stock".Length..];
        if (selected is not null)
        {
            var keys = string.Join('\n', selected.Order(StringComparer.Ordinal));
            version += ":articles:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(keys)));
        }
        var input = new ObservationDocument(document.ExternalId, version, document.Producer, document.Title,
            document.Url, document.License, DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture),
            DateOnly.FromDateTime(edition), document.Sha256, snapshot.ProviderUpdatedAt);
        var received = observations.OfType<JorfDecision>().Count();
        var capture = new ObservationSnapshot(JorfConnector.Source, input, observations, received, 0,
            new Dictionary<string, int> { ["nominal_decision"] = 1 });

        await using var db = await dataSource.OpenConnectionAsync(token);
        await using var tx = await db.BeginTransactionAsync(token);
        CommandDefinition Command(string sql, object args) => new(sql, args, tx, cancellationToken: token);
        var revision = await SnapshotStore.LockSourceAsync(db, tx, JorfConnector.Source, token);

        if (selected is not null)
        {
            var stock = await db.QuerySingleOrDefaultAsync<(string Filename, string Hash)>(Command(
                PublishedStock, new { }));
            if (stock != (document.ExternalId, document.Sha256) || window.Start != new DateOnly(1990, 1, 1) ||
                window.End != input.PublishedOn ||
                !selected.SetEquals(observations.OfType<JorfDecision>().Select(o => o.Fact.ArticleId)))
                throw new InvalidDataException("La sélection ne correspond pas au dernier stock intégral publié.");
        }
        else
        {
            if (await db.ExecuteScalarAsync<bool>(Command("""
                SELECT EXISTS (
                    SELECT FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                    WHERE b.source = 'jorf' AND b.edition_order = @edition AND split_part(d.version, ':', 3) = 'stock'
                      AND d.sha256 <> @Sha256
                )
                """, new { edition, document.Sha256 })))
                throw new InvalidDataException("L’empreinte du stock JORF a changé à date d’édition égale.");

            var latest = await db.QuerySingleOrDefaultAsync<(DateTime? Edition, string Hash, int Count)>(Command("""
                SELECT b.edition_order, d.sha256, b.received
                FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
                WHERE b.source = 'jorf' AND b.coverage_start = @Start
                  AND (b.coverage_end = @End OR (@Full AND b.coverage_end = d.published_on))
                ORDER BY b.edition_order DESC, b.revision DESC LIMIT 1
                """, new { Start = window.Start.ToDateTime(TimeOnly.MinValue), End = window.End.ToDateTime(TimeOnly.MinValue), Full = window.Start == new DateOnly(1990, 1, 1) && window.End == input.PublishedOn }));
            if (latest.Edition > edition)
                return new(null, revision, "superseded", 0);
            if (latest.Count * 0.8 > received && latest.Hash != document.Sha256)
                throw new InvalidDataException("La couverture du stock JORF est anormalement réduite.");
        }

        // Separate archive and selection receipts. An omitted fact is not a withdrawal.
        var scope = "stock:" + document.Sha256 + ":" + version;
        var result = await SnapshotStore.AcceptAsync(db, tx, capture, scope, null, token);
        async Task<bool> SelectionWithdrawnAsync() =>
            selected is not null && await db.ExecuteScalarAsync<int>(Command("""
                SELECT count(DISTINCT d.article_id) FROM ingestion.nominal_decision_observation d
                JOIN ingestion.public_observation proof ON proof.id = d.observation_id
                WHERE d.batch_id = @BatchId
                """, new { result.BatchId })) != selected.Count;

        if (result.Outcome == "unchanged" && await SelectionWithdrawnAsync())
            return new(null, revision, "withdrawn", 0);
        if (result.Outcome != "accepted")
            return result;
        if (result.Observations == 0)
            return new(null, revision, "withdrawn", 0);

        await db.ExecuteAsync(Command("""
            UPDATE ingestion.batch SET native_publication = true, edition_order = @edition,
                coverage_start = @start, coverage_end = @end
            WHERE id = @BatchId;
            SELECT ingestion.link_jorf_withdrawals(@BatchId, NULL)
            """, new
        {
            result.BatchId,
            edition,
            start = selected is null ? window.Start.ToDateTime(TimeOnly.MinValue) : (DateTime?)null,
            end = selected is null ? window.End.ToDateTime(TimeOnly.MinValue) : (DateTime?)null
        }));

        foreach (var group in observations.OfType<JorfDecision>().Chunk(2048))
        {
            var rows = group.Select(x => new
            {
                key = x.Evidence.ExternalId,
                person = x.PersonKey,
                kind = x.Fact.Kind,
                text_id = x.Act.JorfText,
                article_id = x.Fact.ArticleId,
                title = x.Act.Title,
                nor = x.Act.Nor,
                excerpt = x.Fact.Excerpt,
                signed = x.Act.SignedAt,
                effective = x.Fact.EffectiveAt,
                published = x.Act.PublishedAt,
                context_locator = x.Fact.ContextLocator,
                context_excerpt = x.Fact.ContextExcerpt,
                role = x.Fact.ExtractedRoleTitle,
                government = x.Fact.GovernmentRole,
                issuer = x.Fact.Cabinet is { } cabinet ? new
                {
                    authorityLocator = cabinet.AuthorityLocator,
                    authorityExcerpt = cabinet.AuthorityExcerpt,
                    signatureLocator = cabinet.SignatureLocator,
                    signatureExcerpt = cabinet.SignatureExcerpt
                } : null
            });
            await db.ExecuteAsync(Command("""
                INSERT INTO ingestion.nominal_decision_observation
                    (observation_id, batch_id, person_key, decision_kind, text_id, article_id, title, nor, excerpt,
                     signed_on, effective_on, published_on, context_locator, context_excerpt,
                     extracted_role_title, government_role, cabinet_issuer)
                SELECT proof.id, proof.batch_id, item.person, item.kind, item.text_id, item.article_id, item.title,
                       item.nor, item.excerpt, item.signed, item.effective, item.published, item.context_locator,
                       item.context_excerpt, item.role, item.government, item.issuer
                FROM json_to_recordset(@items::json) AS item(key text, person text, kind text, text_id text,
                    article_id text, title text, nor text, excerpt text, signed date, effective date,
                    published date, context_locator text, context_excerpt text, role text, government text, issuer jsonb)
                JOIN ingestion.observation proof ON (proof.batch_id, proof.external_id) = (@BatchId, item.key)
                """, new { result.BatchId, items = JsonSerializer.Serialize(rows) }));
        }
        if (await SelectionWithdrawnAsync())
            return new(null, revision, "withdrawn", 0);

        await tx.CommitAsync(token);
        return result;
    }

    private static List<Observation> Decisions(JorfSnapshot snapshot, HashSet<string>? selected, CancellationToken token)
    {
        var items = new List<Observation>();
        var decisions = new Dictionary<string, JorfDecision>(StringComparer.Ordinal);
        foreach (var act in snapshot.Acts)
        {
            var published = DateOnly.ParseExact(act.PublishedAt, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var fact in act.Facts)
            {
                token.ThrowIfCancellationRequested();
                if (selected is not null && !selected.Contains(fact.ArticleId))
                    continue;

                var person = "jorf:person:" + fact.Id;
                var key = "jorf:decision:" + fact.Id;
                var evidence = new ObservationEvidence(key, fact.Locator, "official_decision", published,
                    [act.Url, "https://www.legifrance.gouv.fr/jorf/article_jo/" + fact.ArticleId],
                    SourceRecordId: key, WithdrawalAliases: [person], DocumentAliases: [act.JorfText, fact.ArticleId]);
                var decision = new JorfDecision(evidence, person, act, fact);
                if (!decisions.TryAdd(key, decision))
                {
                    var previous = decisions[key];
                    if (previous.Act != act || previous.Fact != fact)
                        throw new InvalidDataException("La même décision JORF porte des preuves différentes.");
                    continue;
                }

                items.Add(new PersonObservation(evidence with { ExternalId = person, WithdrawalAliases = null },
                    person, "", fact.PersonName));
                items.Add(decision);
                if (fact.Cabinet is not { } cabinet || CabinetMandates.Appointment(cabinet) is not
                    [_, OrganizationObservation office, PositionObservation role])
                    continue;

                ObservationEvidence Linked(ObservationEvidence proof) => evidence with
                {
                    ExternalId = proof.ExternalId,
                    Locator = proof.Locator
                };
                items.Add(office with { Evidence = Linked(office.Evidence) });
                items.Add(role with { PersonKey = person, Evidence = Linked(role.Evidence), SourcePublishedOn = published });
            }
        }
        return items;
    }
}
