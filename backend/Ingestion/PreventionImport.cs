using System.Security.Cryptography;
using System.Text;
using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed record PreventionFact(
    string Id, SourceDocument Document, string Number, string Title, string? Date, string Locator,
    string ReferenceUrl, string? Outcome = null, string? Scope = null, string? TransferTo = null,
    string? EffectiveAt = null, string? Excerpt = null);

internal sealed class PreventionImport(
    EthicsConnector ethics, RecusalConnector recusals, GraphStore graph, ImportRunner runner, TimeProvider clock,
    ILogger<PreventionImport> logger)
{
    public const string ArchiveSource = "recusals-stock";

    public Task<bool> RunAsync(string source, CancellationToken cancellationToken) =>
        runner.RunAsync(source, async (runId, lease, token) =>
        {
            PreventionFact[] facts;
            var rejected = 0;
            var duplicates = 0;
            if (source == EthicsConnector.Source)
            {
                var opinions = await ethics.ReadAsync(token);
                facts = opinions.Select(opinion => new PreventionFact(opinion.Id, opinion.Document,
                    opinion.Number, opinion.Category, opinion.OpinionDate, opinion.Locator, opinion.ReferenceUrl,
                    Outcome: opinion.Outcome)).ToArray();
            }
            else if (source == ArchiveSource)
            {
                var measures = await recusals.ReadHistoricalAsync(token);
                facts = measures.Measures.Select(measure => new PreventionFact(measure.Id,
                    measure.Document with
                    {
                        Id = ArchiveDocumentId(measure.Document),
                        Url = JorfConnector.ExportBaseUrl + measure.Document.Filename
                    },
                    measure.ActNumber, measure.Role, measure.SignedAt, measure.Locator, measure.Document.Url,
                    Scope: measure.Scope, TransferTo: measure.TransferTo, EffectiveAt: measure.EffectiveAt,
                    Excerpt: measure.Passage)).ToArray();
            }
            else
            {
                var registry = await recusals.ReadAsync(token);
                rejected = registry.Rejected;
                duplicates = registry.Duplicates;
                facts = registry.Decrees.Select(measure => new PreventionFact(measure.Id, measure.Document,
                    measure.ActNumber, measure.Role, measure.SignedAt, measure.Locator, measure.ReferenceUrl)).ToArray();
            }

            if (facts.Length < Math.Max(1, lease.Records * 0.8) || rejected > (facts.Length + rejected + duplicates) * 0.2)
            {
                throw new InvalidDataException("La couverture de la source est anormalement réduite.");
            }

            var documentIds = facts.Select(fact => fact.Document.Id).Distinct().Order(StringComparer.Ordinal).ToArray();
            var version = string.Join('|', documentIds);
            if (version != lease.CollectionVersion)
            {
                await graph.WritePreventionAsync(source, runId, facts, token);
            }

            var unchanged = await graph.AcceptPreventionAsync(source, runId, documentIds, version,
                facts.Length, rejected, duplicates, clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(source, "valid", facts.Length);
            ImportRunner.Count(source, "rejected", rejected);
            ImportRunner.Count(source, "duplicate", duplicates);
            logger.LogInformation("Import {Source} {ImportId}. {Facts} références attestées, {Rejected} écartées, {Duplicates} doublons",
                source, runId, facts.Length, rejected, duplicates);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");

    private static string ArchiveDocumentId(SourceDocument document)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"1\n{document.Filename}\n{document.Id}"));
        return $"{ArchiveSource}:{Convert.ToHexStringLower(digest)}";
    }
}
