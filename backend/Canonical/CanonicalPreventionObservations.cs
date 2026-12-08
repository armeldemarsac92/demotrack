using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Demotrack.Ingestion;

namespace Demotrack.Canonical;

internal sealed class EthicsObservations(EthicsConnector connector) : ISourceConnector
{
    public string SourceKey => EthicsConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var opinions = await connector.ReadAsync(cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var catalogue = opinions[0].Document;
        var collectedAt = PreventionDocuments.CollectedAt(catalogue);
        var html = PreventionDocuments.From(catalogue, catalogue.Sha256);
        var observations = opinions.Select(opinion =>
        {
            var date = PreventionDocuments.Date(opinion.OpinionDate);
            var evidence = new ObservationEvidence(opinion.Id, opinion.Locator, "official_record", date,
                [opinion.ReferenceUrl], WithdrawalKeys: [new("document", opinion.ReferenceUrl)], Document: html);
            return new EthicsOpinionObservation(evidence, opinion.Number, date, opinion.Category, opinion.Outcome,
                opinion.ReferenceUrl, opinion.NominalSubjectName is { } name ? ObservationNames.Normalize(name) : null);
        }).ToArray();

        // Version the collection of public references, independent of changes elsewhere on the HTML page.
        var references = observations.OrderBy(opinion => opinion.Evidence.ExternalId, StringComparer.Ordinal).Select(opinion => new
        {
            Id = opinion.Evidence.ExternalId, opinion.Number, opinion.OpinionOn, opinion.Category, opinion.Outcome,
            opinion.ReferenceUrl, opinion.NormalizedSubjectName
        });
        var document = new ObservationDocument("ethics:catalogue", "rules:2",
            catalogue.Producer, catalogue.Title + " – références d’avis", catalogue.Url, catalogue.License, collectedAt,
            PublishedOn: null, PreventionDocuments.Digest(new { catalogue.Producer, catalogue.Title, catalogue.License, references }));
        return new ObservationSnapshot(SourceKey, document, observations, opinions.Count, 0,
            new Dictionary<string, int> { ["ethics_opinion"] = 1 });
    }
}

internal sealed class RecusalObservations(RecusalConnector connector) : ISourceConnector
{
    public string SourceKey => RecusalConnector.Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var register = await connector.ReadAsync(cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        var received = register.Decrees.Length + register.Duplicates + register.Rejected;
        if (register.Decrees.Length == 0 || register.Rejected > received * 0.2)
            throw new InvalidDataException("La couverture du registre des déports est anormalement réduite.");

        var source = register.Decrees[0].Document;
        var updatedAt = register.ProviderUpdatedAt.ToUniversalTime();
        var document = new ObservationDocument(
            source.ExternalId, updatedAt.ToString("O", CultureInfo.InvariantCulture), source.Producer,
            source.Title, source.Url, source.License, PreventionDocuments.CollectedAt(source),
            PublishedOn: null, source.Sha256, updatedAt);
        var observations = register.Decrees.Select(decree => new RecusalObservation(
            new ObservationEvidence(decree.Id, decree.Locator, "official_record", DateOnly.FromDateTime(updatedAt.UtcDateTime),
                [decree.ReferenceUrl]), decree.ActNumber, decree.Role, PreventionDocuments.Date(decree.SignedAt),
            decree.ReferenceUrl)).ToArray();
        return new ObservationSnapshot(SourceKey, document, observations, received, register.Rejected,
            new Dictionary<string, int> { ["recusal"] = 1 });
    }
}

internal sealed class RecusalArchiveObservations(RecusalConnector connector) : ISourceConnector
{
    public const string Source = "recusals-stock";
    public string SourceKey => Source;

    public async Task<ObservationSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var measures = await connector.ReadHistoricalAsync(cancellationToken);
        using var activity = Telemetry.Activities.StartActivity("canonical.normalize");
        if (measures.Count == 0 || !JorfConnector.TryStockEditionOrder(measures[0].Document.Filename, out var edition))
            throw new InvalidDataException("L’édition du stock JORF des déports est invalide.");

        var firstArticle = measures[0].Document;
        var archive = firstArticle.Filename;
        var manifest = measures.OrderBy(measure => measure.Document.ExternalId, StringComparer.Ordinal)
            .Select(measure => new { measure.Document.ExternalId, measure.Document.Sha256 });
        var document = new ObservationDocument("recusals-stock:manifest", archive, firstArticle.Producer,
            "JORF – articles de déport vérifiés dans le stock", JorfConnector.ExportBaseUrl + archive,
            firstArticle.License, PreventionDocuments.CollectedAt(firstArticle), DateOnly.FromDateTime(edition),
            PreventionDocuments.Digest(manifest), new DateTimeOffset(edition, TimeSpan.Zero));
        var observations = measures.Select(measure =>
        {
            var article = PreventionDocuments.From(measure.Document, archive);
            var evidence = new ObservationEvidence(measure.Id, measure.Locator, "official_decision", article.PublishedOn,
                [measure.ReferenceUrl], Document: article);
            return new RecusalObservation(evidence, measure.ActNumber, measure.Role, PreventionDocuments.Date(measure.SignedAt),
                article.Url, measure.Scope, measure.TransferTo, PreventionDocuments.OptionalDate(measure.EffectiveAt),
                measure.Passage);
        }).ToArray();
        return new ObservationSnapshot(SourceKey, document, observations, measures.Count, 0,
            new Dictionary<string, int> { ["recusal"] = 1 });
    }
}

internal static class PreventionDocuments
{
    public static ObservationDocument From(SourceDocument document, string version, DateTimeOffset? providerUpdatedAt = null) =>
        new(document.ExternalId, version, document.Producer, document.Title, document.Url, document.License,
            CollectedAt(document), OptionalDate(document.PublishedAt), document.Sha256, providerUpdatedAt);

    public static DateTimeOffset CollectedAt(SourceDocument document) =>
        DateTimeOffset.Parse(document.CollectedAt, CultureInfo.InvariantCulture);

    public static DateOnly Date(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateOnly? OptionalDate(string? value) => value is null ? null : Date(value);

    public static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
