using Demotrack.Graph;

namespace Demotrack.Ingestion;

internal sealed record PreventionFact(
    string Id, SourceDocument Document, string Number, string Title, string? Date, string Locator,
    string ReferenceUrl, string? Outcome = null, string? Scope = null, string? TransferTo = null,
    string? EffectiveAt = null);

internal sealed class PreventionImport(
    EthicsConnector ethics, RecusalConnector recusals, GraphStore graph, ImportRunner runner, TimeProvider clock,
    ILogger<PreventionImport> logger)
{
    public Task<bool> RunAsync(string source, CancellationToken cancellationToken) =>
        runner.RunAsync(source, async (runId, lease, token) =>
        {
            PreventionFact[] facts;
            if (source == EthicsConnector.Source)
            {
                var opinions = await ethics.ReadAsync(token);
                facts = opinions.Select(opinion => new PreventionFact(opinion.Id, opinion.Document,
                    opinion.Number, opinion.Category, opinion.OpinionDate, opinion.Locator, opinion.ReferenceUrl,
                    Outcome: opinion.Outcome)).ToArray();
            }
            else
            {
                var measures = await recusals.ReadAsync(token);
                facts = measures.Select(measure => new PreventionFact(measure.Id,
                    measure.Document with { Url = JorfConnector.ExportBaseUrl + measure.Document.Filename },
                    measure.ActNumber, measure.Role, measure.SignedAt, measure.Locator, measure.ReferenceUrl,
                    Scope: measure.Scope, TransferTo: measure.TransferTo, EffectiveAt: measure.EffectiveAt)).ToArray();
            }

            if (facts.Length < Math.Max(1, lease.Records * 0.8))
            {
                throw new InvalidDataException("La couverture de la source est anormalement réduite.");
            }

            var documentIds = facts.Select(fact => fact.Document.Id).Distinct().Order(StringComparer.Ordinal).ToArray();
            var version = string.Join('|', documentIds);
            if (version != lease.CollectionVersion)
            {
                await graph.WritePreventionAsync(source, runId, facts, token);
            }

            var unchanged = await graph.AcceptPreventionAsync(source, runId, documentIds, version, facts.Length,
                clock.GetUtcNow().ToString("O"), token);
            ImportRunner.Count(source, "valid", facts.Length);
            logger.LogInformation("Import {Source} {ImportId}. {Facts} mesures ou références attestées par la source",
                source, runId, facts.Length);
            return unchanged;
        }, cancellationToken, changedOutcome: "accepted");
}
