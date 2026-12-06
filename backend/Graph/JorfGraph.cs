using Demotrack.Ingestion;

namespace Demotrack.Graph;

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
            RETURN run.id AS id
            """,
            new
            {
                runId, documentId = snapshot.Document.Id, now, status = unchanged ? "unchanged" : "succeeded",
                received = snapshot.Articles + snapshot.Texts, valid = factCount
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
            RETURN document.id LIMIT 1
            """, null, write: false, cancellationToken);
        return rows.Count > 0;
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
