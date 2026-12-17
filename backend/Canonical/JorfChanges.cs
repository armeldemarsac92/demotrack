using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Demotrack.Ingestion;
using Npgsql;

namespace Demotrack.Canonical;

internal sealed record JorfChanges(IReadOnlyList<JorfArticleScope> Articles, IReadOnlyList<JorfTextScope> Texts,
    IReadOnlyList<JorfRemovedNominalObject> Removed)
{
    internal HashSet<string> DocumentKeys() => Articles.Select(a => a.ArticleId)
        .Concat(Texts.Select(t => t.TextId)).Concat(Removed.Select(r => r.Id)).ToHashSet(StringComparer.Ordinal);

    internal static async Task<JorfChanges?> ReadAsync(NpgsqlConnection db, NpgsqlTransaction tx, JorfSnapshot snapshot,
        IEnumerable<NominalDecisionObservation> decisions, DateTime edition, CancellationToken token,
        JorfArticleScope[]? supplement = null)
    {
        var articles = supplement ?? snapshot.ReplacedArticles ?? [];
        var scopes = articles.Select(a => (a.TextId, a.ArticleId, a.PublishedOn)).ToHashSet();
        if (scopes.Count != articles.Count || decisions.Any(d => !scopes.Contains((d.TextId, d.ArticleId, d.PublishedOn))))
            throw new InvalidDataException("La décision n’est pas attestée par l’article de l’édition quotidienne.");

        var document = snapshot.Document;
        var previous = (await db.QueryAsync<(DateTime Edition, DateTime? Start, DateTime? End, bool Conflict, int? Reader)>(
            new CommandDefinition("""
            SELECT b.edition_order, b.coverage_start::timestamp, b.coverage_end::timestamp,
                   b.coverage_start IS NULL AND (d.external_id, d.sha256) <> (@ExternalId, @Sha256),
                   ingestion.jorf_daily_reader(d.version)
            FROM ingestion.batch b JOIN ingestion.document d ON d.id = b.document_id
            WHERE b.source = 'jorf' AND b.edition_order IS NOT NULL AND (
                b.coverage_start IS NOT NULL AND NOT EXISTS (SELECT FROM ingestion.withdrawn_document w WHERE w.id = d.id)
                OR b.edition_order = @edition AND split_part(d.version, ':', 3) = 'daily')
            """, new { edition, document.ExternalId, document.Sha256 }, tx, cancellationToken: token))).AsList();
        if (!previous.Any(p => p.Start.HasValue))
            throw new InvalidDataException("L’archive quotidienne exige un stock JORF accepté.");
        if (previous.Any(p => p.Conflict || p.Reader > JorfStock.MappingRevision))
            throw new InvalidDataException("Cette édition quotidienne a un autre contenu ou un lecteur plus récent.");

        // A reading supplements its own articles. Only the original edition
        // can replace other articles, change a text or announce a removal.
        if (supplement is not null)
            return new(articles, [], []);

        // A historical window only covers its own publication days. A delayed
        // removal still revokes its earlier evidence, even after a new stock.
        var texts = snapshot.ReplacedTexts ?? [];
        var removed = snapshot.RemovedNominalObjects ?? [];
        var later = previous.Where(p => p.Start.HasValue && p.Edition >= edition).ToArray();
        if (later.Length > 0 && (texts.Count > 0 || articles.Count > 0))
        {
            bool Covered(DateOnly day)
            {
                var date = day.ToDateTime(TimeOnly.MinValue);
                return later.Any(p => date >= p.Start && date <= p.End);
            }
            articles = articles.Where(a => !Covered(a.PublishedOn)).ToArray();
            texts = texts.Where(t => !Covered(t.PublishedOn)).ToArray();
            if (articles.Count + texts.Count + removed.Count == 0)
                return null;
        }
        return new(articles, texts, removed);
    }

    // A verified contradiction concerns this holder in this clause of this
    // article. The hash and the review binding also protect against late imports.
    internal static async Task RecordDenialsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        List<JorfReading.Denial> denials, CancellationToken token)
    {
        if (denials.Count == 0)
            return;
        var batches = await db.QueryAsync<Guid>(new CommandDefinition("""
            INSERT INTO ingestion.nominal_article_scope AS article
                (batch_id, text_id, article_id, published_on, denied_delegations)
            SELECT batch, text, article, day, jsonb_object_agg(proof, review)
            FROM json_to_recordset(@denials::json) d(batch uuid, text text, article text, day date, proof text, review uuid)
            GROUP BY batch, text, article, day
            ON CONFLICT (batch_id, text_id, article_id) DO UPDATE
                SET denied_delegations = coalesce(article.denied_delegations, '{}') || EXCLUDED.denied_delegations
                WHERE NOT coalesce(article.denied_delegations, '{}') @> EXCLUDED.denied_delegations
            RETURNING batch_id
            """, new { denials = JsonSerializer.Serialize(denials, JsonSerializerOptions.Web) }, tx, cancellationToken: token));
        foreach (var batch in batches.Distinct())
            await db.ExecuteAsync(new CommandDefinition("SELECT ingestion.apply_jorf_changes(@batch)",
                new { batch }, tx, cancellationToken: token));
    }

    internal Task SaveAsync(NpgsqlConnection db, NpgsqlTransaction tx, Guid batch, CancellationToken token)
    {
        // Keep only the fingerprints needed to recheck a cited passage, including on late arrival.
        static string Digest(string line) => @"\x" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(line)));
        return db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ingestion.nominal_article_scope(batch_id, text_id, article_id, published_on, citations, citations_ordered,
                                                        collective_citations, opening_hash)
            SELECT @batch, text_id, article_id, published_on, citations, true, collective, opening_hash
            FROM json_to_recordset(@articles::json) item(text_id text, article_id text, published_on date,
                                                        citations bytea[], collective bytea[], opening_hash bytea);

            INSERT INTO ingestion.nominal_text_scope(batch_id, text_id, published_on, title_hash, signed_on, nor, issuer_hash)
            SELECT @batch, text_id, published_on, title_hash, signed_on, nor, issuer_hash
            FROM json_to_recordset(@texts::json) item(text_id text, published_on date, title_hash bytea, signed_on date, nor text, issuer_hash bytea);

            INSERT INTO ingestion.jorf_removed_nominal_object(batch_id, object_kind, object_id)
            SELECT @batch, kind, id FROM json_to_recordset(@removed::json) item(kind text, id text);
            """, new
        {
            batch,
            articles = JsonSerializer.Serialize(Articles.Select(a => new
            {
                text_id = a.TextId,
                article_id = a.ArticleId,
                published_on = a.PublishedOn,
                opening_hash = a.Segments is [var first, ..] ? Digest(JorfConnector.CabinetLine(first)) : null,
                citations = a.Segments?.Select(s => Digest(a.Title + "\n" + s)),
                collective = a.Segments is not { Length: > 0 } lines ? null : JorfConnector.CollectiveEntries(a.Title, lines)
                    .Select(entry => Digest(JorfConnector.CabinetLine(lines[entry.Header]) + "\n" +
                        JorfConnector.CabinetLine(lines[entry.Index])))
            })),
            texts = JsonSerializer.Serialize(Texts.Select(t => new
            {
                text_id = t.TextId,
                published_on = t.PublishedOn,
                title_hash = t.Title is null ? null : Digest(t.Title),
                signed_on = t.SignedOn,
                nor = t.Nor,
                issuer_hash = t.Issuer is null ? null : Digest(t.Issuer)
            })),
            removed = JsonSerializer.Serialize(Removed.Select(r => new
            {
                kind = r.Kind switch
                {
                    JorfNominalObjectKind.TextStructure => "text_structure",
                    JorfNominalObjectKind.TextVersion => "text_version",
                    JorfNominalObjectKind.Article => "article",
                    _ => throw new InvalidDataException("Objet retiré du JORF inconnu.")
                },
                id = r.Id
            }))
        }, tx, cancellationToken: token));
    }
}
