using System.Globalization;
using Demotrack.Ingestion;

namespace Demotrack.Graph;

internal sealed record JorfStockCoverage(
    string Selector, DateOnly CoverageStart, DateOnly CoverageEnd, string DocumentId, string Filename,
    string Sha256, DateOnly ArchiveDate);

internal sealed partial class GraphStore
{
    private const string JorfEvidence =
        "document {.*, archivePublishedAt: document.publishedAt, publishedAt: proof.publishedAt, " +
        "externalId: text.id, title: proof.title, recordUrl: proof.url, locator: proof.locator, nature: 'official-act'}";

    public async Task WriteJorfAsync(string runId, JorfSnapshot snapshot, CancellationToken cancellationToken)
    {
        const string source = "jorf";
        var document = snapshot.Document;
        await WriteDocumentAsync(source, runId, document, cancellationToken);

        var records = snapshot.Acts.SelectMany(act => act.Facts.Select(fact => new Dictionary<string, object?>
        {
            ["textId"] = act.JorfText, ["nor"] = act.Nor, ["title"] = act.Title,
            ["nature"] = act.Nature, ["url"] = act.Url, ["publishedAt"] = act.PublishedAt,
            ["signedAt"] = act.SignedAt, ["authority"] = act.Authority, ["ministry"] = act.Ministry,
            ["decisionId"] = $"jorf:decision:{fact.Id}", ["personId"] = $"jorf:person:{fact.Id}",
            ["kind"] = fact.Kind, ["personName"] = fact.PersonName, ["effectiveAt"] = fact.EffectiveAt,
            ["articleId"] = fact.ArticleId, ["locator"] = fact.Locator, ["excerpt"] = fact.Excerpt
        }));
        foreach (var batch in records.Chunk(250))
        {
            await WriteOwnedAsync(runId, document.Id,
                """
                MATCH (document:SourceDocument {id: $documentId})
                UNWIND $rows AS row
                WITH document, row WHERE none(id IN [row.personId, row.decisionId] WHERE EXISTS {
                    MATCH (tombstone:Withdrawal {id: id}) WHERE tombstone.purgedAt IS NOT NULL
                })
                MERGE (text:LegalText {id: row.textId})
                MERGE (person:Person {id: row.personId})
                ON CREATE SET person.name = row.personName, person.searchName = row.personName,
                    person.resolutionStatus = 'source-scoped', person.createdAt = document.collectedAt
                MERGE (decision:Decision {id: row.decisionId})
                ON CREATE SET decision.kind = row.kind
                MERGE (person)-[:SUBJECT_OF]->(decision)
                MERGE (decision)-[:ESTABLISHED_BY]->(text)
                MERGE (text)-[:SUPPORTED_BY]->(document)
                MERGE (decision)-[proof:SUPPORTED_BY]->(document)
                SET proof.nor = row.nor, proof.title = row.title, proof.nature = row.nature, proof.url = row.url,
                    proof.publishedAt = row.publishedAt, proof.signedAt = row.signedAt, proof.authority = row.authority,
                    proof.ministry = row.ministry, proof.effectiveAt = row.effectiveAt, proof.articleId = row.articleId,
                    proof.locator = row.locator, proof.excerpt = row.excerpt
                """, new Dictionary<string, object?> { ["rows"] = batch }, cancellationToken, source, allowEmpty: true);
        }
    }

    public async Task CompleteJorfAsync(
        string runId, JorfSnapshot snapshot, bool unchanged, string now, CancellationToken cancellationToken)
    {
        var factCount = snapshot.Acts.Sum(act => act.Facts.Count);
        var rows = await ExecuteAsync(
            """
            MATCH (state:SourceState {id: 'jorf'})
            SET state.lockVersion = coalesce(state.lockVersion, 0) + 1
            WITH state WHERE state.owner = $runId AND state.leaseUntil >= datetime()
            MATCH (run:ImportRun {id: $runId}), (document:SourceDocument {id: $documentId})
            SET state.publishedAt = CASE WHEN state.publishedAt IS NULL OR state.publishedAt < document.publishedAt
                    THEN document.publishedAt ELSE state.publishedAt END,
                state.lastSuccessfulAt = $now, state.owner = null, state.leaseUntil = null
            SET run.finishedAt = $now, run.status = $status, run.publishedAt = document.publishedAt,
                run.received = $received, run.valid = $valid, run.rejected = 0, run.unresolved = $valid,
                run.duplicates = 0
            MERGE (run)-[:USED]->(document)
            SET document.imported = true
            FOREACH (_ IN CASE WHEN $stockSelector IS NOT NULL AND $status = 'succeeded' THEN [1] ELSE [] END |
                SET document.stockSelector = $stockSelector,
                    document.coverageStart = $coverageStart, document.coverageEnd = $coverageEnd)
            RETURN run.id AS id
            """,
            new
            {
                runId, documentId = snapshot.Document.Id, now, status = unchanged ? "unchanged" : "succeeded",
                received = snapshot.Articles + snapshot.Texts, valid = factCount,
                stockSelector = snapshot.Stock?.Selector,
                coverageStart = snapshot.Stock?.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                coverageEnd = snapshot.Stock?.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }, write: true, cancellationToken);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("La publication JORF a perdu son verrou.");
        }
    }

    public async Task<bool> IsImportedDocumentAsync(string id, CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {id: $id, imported: true}) RETURN document.id
            """,
            new { id }, write: false, cancellationToken);
        return rows.Count > 0;
    }

    public async Task<bool> HasJorfStockAsync(CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {connector: 'jorf', imported: true})
            WHERE document.filename STARTS WITH 'Freemium_jorf_global_'
                AND coalesce(document.stockSelector = 'stock', document.id = 'jorf:' + document.sha256)
            RETURN document.id LIMIT 1
            """, null, write: false, cancellationToken);
        return rows.Count > 0;
    }

    public async Task<JorfStockCoverage[]> JorfStockCoverageAsync(CancellationToken cancellationToken)
    {
        var rows = await ExecuteAsync(
            """
            MATCH (document:SourceDocument {connector: 'jorf', imported: true})
            WHERE document.filename STARTS WITH 'Freemium_jorf_global_'
                AND document.sha256 IS NOT NULL AND document.publishedAt IS NOT NULL
            WITH document, coalesce(document.stockSelector, CASE
                WHEN document.id = 'jorf:' + document.sha256 THEN 'stock'
                WHEN document.id STARTS WITH 'jorf:' + document.sha256 + ':year:'
                    THEN 'stock:' + split(document.id, ':')[3]
                END) AS selector
            WHERE selector IS NOT NULL
            ORDER BY document.publishedAt DESC, document.filename DESC, document.collectedAt DESC, document.id DESC
            WITH selector, head(collect(document)) AS document
            RETURN selector, document.id AS documentId, document.filename AS filename, document.sha256 AS sha256,
                document.publishedAt AS archiveDate, document.coverageStart AS coverageStart,
                document.coverageEnd AS coverageEnd
            ORDER BY selector
            """, null, write: false, cancellationToken);

        return rows.Select(row =>
        {
            var selector = (string)row["selector"];
            var archiveDate = ReadJorfDate((string)row["archiveDate"]);
            var (start, end) = row["coverageStart"] is string startDate && row["coverageEnd"] is string endDate
                ? (ReadJorfDate(startDate), ReadJorfDate(endDate))
                : LegacyJorfCoverage(selector, archiveDate);
            return new JorfStockCoverage(selector, start, end, (string)row["documentId"],
                (string)row["filename"], (string)row["sha256"], archiveDate);
        }).ToArray();
    }

    private static DateOnly ReadJorfDate(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static (DateOnly Start, DateOnly End) LegacyJorfCoverage(string selector, DateOnly archiveDate)
    {
        if (selector == "stock")
        {
            return (archiveDate.AddDays(-JorfConnector.RecentPublicationDays), archiveDate);
        }

        var year = int.Parse(selector.AsSpan(6), CultureInfo.InvariantCulture);
        return (new DateOnly(year, 1, 1), year == archiveDate.Year ? archiveDate : new DateOnly(year, 12, 31));
    }

    public Task<Dictionary<string, object?>?> JorfPersonAsync(string id, CancellationToken cancellationToken) =>
        SingleMapAsync(
            $$"""
            MATCH (person:Person {id: $id})
            WHERE NOT EXISTS { MATCH (:Withdrawal {id: person.id}) }
            WITH person, COLLECT {
                MATCH (person)-[:SUBJECT_OF]->(decision:Decision)-[:ESTABLISHED_BY]->(text:LegalText)
                MATCH (decision)-[proof:SUPPORTED_BY]->(document:SourceDocument {connector: 'jorf', imported: true})
                WHERE NOT EXISTS { MATCH (:Withdrawal {id: decision.id}) }
                WITH decision, proof, text, document ORDER BY document.publishedAt DESC, document.id
                WITH decision, collect(proof)[0] AS preferred, collect({{JorfEvidence}}) AS sources
                RETURN decision { .id, .kind, title: preferred.title, nor: preferred.nor,
                    publishedAt: preferred.publishedAt, signedAt: preferred.signedAt, effectiveAt: preferred.effectiveAt,
                    authority: preferred.authority, ministry: preferred.ministry, excerpt: preferred.excerpt, sources: sources } AS item
                ORDER BY item.publishedAt DESC, item.id LIMIT 100
            } AS decisions
            WHERE size(decisions) > 0
            RETURN person { .id, .name, .resolutionStatus, kind: 'person', positions: [], decisions: decisions } AS data
            """, new { id }, cancellationToken);
}
